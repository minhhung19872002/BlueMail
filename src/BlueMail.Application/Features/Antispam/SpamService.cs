using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using BlueMail.Antispam;
using BlueMail.Dns;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BlueMail.Application.Features.Antispam;

/// <summary>Bayes models in PostgreSQL (spam.bayes_tokens / bayes_totals): global, per tenant, per user.</summary>
public sealed class BayesStore(BlueMailDbContext db)
{
    /// <summary>
    /// Tokens a person's and an organisation's model keep at most (SpamAssassin's bayes_expiry_max_db_size is 150 000). A person
    /// who stored messages of random words and reported them as spam added 3000 rows a message, outside the mailbox quota
    /// (BUG-326). Past the bound a lesson still counts the tokens the model knows and adds no new ones.
    /// </summary>
    public const int MaxUserTokens = 150_000;

    public const int MaxTenantTokens = 1_000_000;

    public static int? MaxTokens(BayesScope scope) => scope switch
    {
        BayesScope.User => MaxUserTokens,
        BayesScope.Tenant => MaxTenantTokens,
        _ => null,
    };

    public async Task<IReadOnlyList<IBayesModel>> LoadAsync(Guid tenantId, Guid? userId, IReadOnlyList<string> tokens, CancellationToken ct)
    {
        var ids = tokens.Select(Tokenizer.Id).Distinct().ToArray();
        var scopes = new List<(short Scope, Guid Id)> { ((short)BayesScope.Global, Guid.Empty), ((short)BayesScope.Tenant, tenantId) };
        if (userId is { } u)
        {
            scopes.Add(((short)BayesScope.User, u));
        }

        var models = new List<IBayesModel>();
        foreach (var (scope, id) in scopes)
        {
            var total = await db.BayesTotals.AsNoTracking().FirstOrDefaultAsync(t => t.Scope == scope && t.ScopeId == id, ct);
            if (total is null || total.SpamMessages < Bayes.MinTrainingPerClass || total.HamMessages < Bayes.MinTrainingPerClass)
            {
                continue; // not trained enough to say anything
            }

            var m = new InMemoryBayesModel((BayesScope)scope);
            m.SetTotals(total.SpamMessages, total.HamMessages);
            foreach (var t in await db.BayesTokens.AsNoTracking().Where(t => t.Scope == scope && t.ScopeId == id && ids.Contains(t.Token)).ToListAsync(ct))
            {
                m.Set(t.Token, new TokenCounts(t.Spam, t.Ham));
            }

            models.Add(m);
        }

        return models;
    }

    /// <summary>Adds (delta 1) or removes (delta -1) one message's tokens to a model, atomically per token.</summary>
    public async Task ApplyAsync(BayesScope scope, Guid scopeId, IEnumerable<string> tokens, bool spam, int delta, CancellationToken ct)
    {
        var ids = tokens.Select(Tokenizer.Id).Distinct().ToArray();
        var s = (short)scope;
        var (ds, dh) = spam ? (delta, 0) : (0, delta);
        var c = (NpgsqlConnection)db.Database.GetDbConnection();
        if (c.State != System.Data.ConnectionState.Open)
        {
            await db.Database.OpenConnectionAsync(ct);
        }

        // First the model's one row, which holds up every other lesson for this model until the transaction ends: two people reporting mail
        // with the same words locked the words in different orders, and the database cancelled one lesson (BUG-528).
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO spam.bayes_totals (scope, scope_id, spam_messages, ham_messages) VALUES (@s, @id, GREATEST(@ds, 0), GREATEST(@dh, 0))
            ON CONFLICT (scope, scope_id) DO UPDATE
              SET spam_messages = GREATEST(spam.bayes_totals.spam_messages + @ds, 0), ham_messages = GREATEST(spam.bayes_totals.ham_messages + @dh, 0)
            """, c))
        {
            cmd.Parameters.AddWithValue("s", s);
            cmd.Parameters.AddWithValue("id", scopeId);
            cmd.Parameters.AddWithValue("ds", ds);
            cmd.Parameters.AddWithValue("dh", dh);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var full = false;
        if (delta > 0 && MaxTokens(scope) is { } max)
        {
            await using var count = new NpgsqlCommand(
                "SELECT count(*) FROM (SELECT 1 FROM spam.bayes_tokens WHERE scope = @s AND scope_id = @id LIMIT @max) k", c);
            count.Parameters.AddWithValue("s", s);
            count.Parameters.AddWithValue("id", scopeId);
            count.Parameters.AddWithValue("max", max);
            full = (long)(await count.ExecuteScalarAsync(ct))! + ids.Length > max;
        }

        // A full model counts only tokens it has; a lesson taken back drops the tokens nothing counts any more.
        await using (var cmd = new NpgsqlCommand(full || delta < 0
            ? """
              UPDATE spam.bayes_tokens SET spam = GREATEST(spam + @ds, 0), ham = GREATEST(ham + @dh, 0)
              WHERE scope = @s AND scope_id = @id AND token = ANY(@ids)
              """
            : """
              INSERT INTO spam.bayes_tokens (scope, scope_id, token, spam, ham)
              SELECT @s, @id, t, GREATEST(@ds, 0), GREATEST(@dh, 0) FROM unnest(@ids) AS t
              ON CONFLICT (scope, scope_id, token) DO UPDATE
                SET spam = GREATEST(spam.bayes_tokens.spam + @ds, 0), ham = GREATEST(spam.bayes_tokens.ham + @dh, 0)
              """, c))
        {
            cmd.Parameters.AddWithValue("s", s);
            cmd.Parameters.AddWithValue("id", scopeId);
            cmd.Parameters.AddWithValue("ds", ds);
            cmd.Parameters.AddWithValue("dh", dh);
            cmd.Parameters.AddWithValue("ids", ids);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        if (delta < 0)
        {
            await using var drop = new NpgsqlCommand(
                "DELETE FROM spam.bayes_tokens WHERE scope = @s AND scope_id = @id AND token = ANY(@ids) AND spam = 0 AND ham = 0", c);
            drop.Parameters.AddWithValue("s", s);
            drop.Parameters.AddWithValue("id", scopeId);
            drop.Parameters.AddWithValue("ids", ids);
            await drop.ExecuteNonQueryAsync(ct);
        }
    }
}

/// <summary>
/// Learning from "Report spam" / "Not spam" (PROMPT 6.9): the user's model learns fully, the tenant's model too
/// (it weighs less at classification). Reporting the same message twice does nothing; changing one's mind
/// removes the earlier lesson first. One person adds at most <see cref="MaxTenantLessonsPerDay"/> lessons a day to the
/// organisation's model: a single account (a careless or a taken-over one) cannot teach everyone's filter that a word or a
/// sender is spam (BUG-195).
/// </summary>
public sealed class SpamLearning(BlueMailDbContext db, PgMailStore store, BayesStore bayes, ILogger<SpamLearning> log)
{
    public const int MaxTenantLessonsPerDay = 100;

    /// <summary>The messages are moved already: one that teaches nothing is logged and stops neither the others nor a phishing report (BUG-518).</summary>
    public async Task LearnAsync(MailboxAccess access, IReadOnlyCollection<Guid> messageIds, bool spam, CancellationToken ct)
    {
        foreach (var id in messageIds.Take(500))
        {
            try
            {
                await LearnOneAsync(access, id, spam, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                log.LogError(e, "Message {Message} taught the spam filter nothing", id);
            }
        }
    }

    private async Task LearnOneAsync(MailboxAccess access, Guid id, bool spam, CancellationToken ct)
    {
        // The mailbox's owner, also when a colleague let in reports: the filter reads the owner's model for this mailbox (BUG-747).
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        if (await db.SpamTrainings.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(t => t.TenantId == access.TenantId && t.UserId == access.PersonId && t.MessageId == id && t.Spam == spam, ct))
        {
            return;
        }

        var input = await SpamInputs.FromStoredAsync(store, access, id, ct);
        if (input is null)
        {
            return;
        }

        var tokens = SpamTokens.Of(input).ToList();
        // The day's lessons are counted and added under the person's lock: reports sent at once each counted the same
        // number and together taught the organisation's model far more than a day's lessons (BUG-311).
        await using var tx = await Common.PersonLock.BeginAsync(db, "spam-lessons", access.PersonId, ct);
        var previous = await db.SpamTrainings.IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.TenantId == access.TenantId && t.UserId == access.PersonId && t.MessageId == id, ct);
        if (previous?.Spam == spam)
        {
            return;
        }

        var toTenant = await db.SpamTrainings.IgnoreQueryFilters()
            .CountAsync(t => t.TenantId == access.TenantId && t.UserId == access.PersonId && t.MessageId != id && t.TenantLearned && t.LearnedAt > since, ct)
            < MaxTenantLessonsPerDay;
        if (previous is not null)
        {
            await bayes.ApplyAsync(BayesScope.User, access.PersonId, tokens, previous.Spam, -1, ct);
            if (previous.TenantLearned)
            {
                await bayes.ApplyAsync(BayesScope.Tenant, access.TenantId, tokens, previous.Spam, -1, ct);
            }

            previous.Spam = spam;
            previous.LearnedAt = DateTimeOffset.UtcNow;
            previous.TenantLearned = toTenant;
        }
        else
        {
            db.SpamTrainings.Add(new SpamTraining
            {
                TenantId = access.TenantId, UserId = access.PersonId, MessageId = id, Spam = spam, LearnedAt = DateTimeOffset.UtcNow, TenantLearned = toTenant,
            });
        }

        await bayes.ApplyAsync(BayesScope.User, access.PersonId, tokens, spam, 1, ct);
        if (toTenant)
        {
            await bayes.ApplyAsync(BayesScope.Tenant, access.TenantId, tokens, spam, 1, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}

/// <summary>Builds scorer inputs from parsed or stored messages.</summary>
public static partial class SpamInputs
{
    public static (IReadOnlyList<(string Href, string Text)> Links, int Images) HtmlFacts(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return ([], 0);
        }

        var links = Anchor().Matches(html).Take(200)
            .Select(m => (WebUtility.HtmlDecode(m.Groups["href"].Value), WebUtility.HtmlDecode(Tag().Replace(m.Groups["text"].Value, " ")).Trim())).ToList();
        return (links, Img().Count(html));
    }

    /// <summary>Content-only input of a stored message (used for learning: connection facts do not matter to Bayes).</summary>
    public static async Task<SpamInput?> FromStoredAsync(PgMailStore store, MailboxAccess access, Guid messageId, CancellationToken ct)
    {
        var m = await store.GetMessageAsync(access, messageId, ct);
        if (m is null)
        {
            return null;
        }

        var content = await store.GetContentAsync(access, messageId, ct);
        var (links, images) = HtmlFacts(content?.Html);
        return new SpamInput
        {
            RemoteIp = IPAddress.None,
            FromAddress = m.From?.Address,
            FromName = m.From?.Name,
            Subject = m.Subject,
            TextBody = content?.Text ?? m.Snippet,
            HtmlBody = content?.Html,
            Images = images,
            Links = links,
        };
    }

    [GeneratedRegex("<a\\b[^>]*\\bhref\\s*=\\s*[\"']?(?<href>[^\"'\\s>]+)[^>]*>(?<text>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex Anchor();

    [GeneratedRegex("<img\\b", RegexOptions.IgnoreCase)]
    private static partial Regex Img();

    [GeneratedRegex("<[^>]+>", RegexOptions.NonBacktracking)]
    private static partial Regex Tag();
}

/// <summary>DNS block list lookups for enabled sources (all off by default, docs/00 Z4).</summary>
public sealed class DnsblChecker(BlueMailDbContext db, DnsClient dns)
{
    /// <summary>The lists of an organisation: a list it switched itself is its own row, which stands in the place of the platform's.</summary>
    public static async Task<IReadOnlyList<DnsblSource>> OfTenantAsync(BlueMailDbContext db, Guid tenantId, CancellationToken ct) =>
        (await db.DnsblSources.AsNoTracking().Where(s => s.TenantId == null || s.TenantId == tenantId).ToListAsync(ct))
            .GroupBy(s => s.Zone, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Order: g.Min(s => s.Id), Source: g.OrderBy(s => s.TenantId is null).First()))
            .OrderBy(x => x.Order).Select(x => x.Source).ToList();

    public async Task<IReadOnlyList<(string Source, double Score)>> CheckAsync(Guid tenantId, IPAddress ip, string? fromDomain, IEnumerable<string> linkHosts,
        CancellationToken ct)
    {
        var sources = (await OfTenantAsync(db, tenantId, ct)).Where(s => s.Enabled).ToList();
        var hits = new List<(string, double)>();
        foreach (var s in sources)
        {
            var names = s.Kind switch
            {
                ListKind.Ip => [ReverseName(ip) + "." + s.Zone],
                ListKind.Domain => fromDomain is null ? [] : new[] { fromDomain + "." + s.Zone },
                _ => linkHosts.Distinct(StringComparer.OrdinalIgnoreCase).Take(10).Select(h => h + "." + s.Zone).ToArray(),
            };
            foreach (var name in names)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var (status, addrs) = await dns.LookupAddressesAsync(name, ipv6: false, cts.Token);
                    // 127.0.0.x answers mean "listed"; 127.255.255.x are error codes (e.g. Spamhaus "query refused").
                    if (status == DnsStatus.Ok && addrs.Any(a => a.GetAddressBytes() is [127, var b, _, _] && b != 255))
                    {
                        hits.Add((s.Name, s.Score));
                        break;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // a slow list never delays mail
                }
            }
        }

        return hits;
    }

    public static string ReverseName(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return $"{b[3]}.{b[2]}.{b[1]}.{b[0]}";
        }

        var hex = Convert.ToHexStringLower(ip.GetAddressBytes());
        return string.Join('.', hex.Reverse());
    }
}

/// <summary>Greylisting (PROMPT 2.3, optional per tenant): a new (network, sender, recipient) is told to retry after 5 minutes.</summary>
public sealed class Greylisting(BlueMailDbContext db)
{
    public static readonly TimeSpan Delay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RetryWindow = TimeSpan.FromHours(24);

    public static string Network(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var b = ip.GetAddressBytes();
        return ip.AddressFamily == AddressFamily.InterNetwork ? $"{b[0]}.{b[1]}.{b[2]}.0/24" : new IPAddress([.. b[..8], .. new byte[8]]) + "/64";
    }

    /// <summary>True when the message may pass now.</summary>
    public async Task<bool> PassAsync(Guid tenantId, IPAddress ip, string sender, string rcpt, CancellationToken ct)
    {
        var net = Network(ip);
        var s = sender.ToLowerInvariant();
        var r = rcpt.ToLowerInvariant();
        var e = await db.Greylist.FirstOrDefaultAsync(g => g.TenantId == tenantId && g.IpNetwork == net && g.Sender == s && g.Recipient == r, ct);
        var now = DateTimeOffset.UtcNow;
        if (e is null)
        {
            db.Greylist.Add(new GreylistEntry { TenantId = tenantId, IpNetwork = net, Sender = s, Recipient = r, FirstSeen = now });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear(); // parallel delivery created it
            }

            return false;
        }

        if (e.PassedAt is { } passed)
        {
            if (now - passed > TimeSpan.FromDays(1))
            {
                e.PassedAt = now; // last seen: a sender still writing is not greylisted again (BUG-387)
                await db.SaveChangesAsync(ct);
            }

            return true;
        }

        if (now - e.FirstSeen < Delay)
        {
            return false;
        }

        if (now - e.FirstSeen > RetryWindow)
        {
            e.FirstSeen = now; // too late: start over
            await db.SaveChangesAsync(ct);
            return false;
        }

        e.PassedAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }
}
