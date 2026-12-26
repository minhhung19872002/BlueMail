using System.Text.Json;
using System.Text.RegularExpressions;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Rules;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Net;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

/// <summary>What a List-Unsubscribe header (RFC 2369) offers, and whether RFC 8058 one-click applies.</summary>
public sealed record UnsubscribeOptions(string? Https, string? Mailto, bool OneClick)
{
    public static UnsubscribeOptions Parse(string? header, string? post)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return new(null, null, false);
        }

        // A stranger's header: without backtracking, linear even when no ">" follows (BUG-165).
        var uris = Regex.Matches(header, "<([^>]+)>", RegexOptions.NonBacktracking).Select(m => m.Groups[1].Value.Trim()).ToList();
        var https = uris.FirstOrDefault(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var mailto = uris.FirstOrDefault(u => u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
        var oneClick = https is not null && post is not null && post.Replace(" ", "", StringComparison.Ordinal)
            .Contains("List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase);
        return new(https, mailto, oneClick);
    }

    public bool Any => Https is not null || Mailto is not null;
}

/// <summary>DONE (handled by BlueMail) or OPEN_URL (the user must confirm on the sender's page).</summary>
public sealed record UnsubscribeResult(string Outcome, string? Url);

public sealed record UnsubscribeCommand(Guid MessageId, Guid? MailboxId) : IRequest<UnsubscribeResult>;

/// <summary>
/// "Unsubscribe" (PROMPT 6.8 phase 8): one-click POST when the sender supports RFC 8058 (DKIM-signed header, as
/// RFC 8058 requires), else a mail to the mailto: address from the user, else the https page for the user to open.
/// </summary>
public sealed class UnsubscribeHandler(MailboxOpener opener, PgMailStore store, BlueMailDbContext db, SafeHttpFetcher http, SystemMail mail, BmSettings settings,
    StackExchange.Redis.IConnectionMultiplexer valkey) : IRequestHandler<UnsubscribeCommand, UnsubscribeResult>
{
    /// <summary>One-click POSTs one person has BlueMail send in an hour: the URL is the sender's, and a message one sent oneself from a
    /// domain one signs for names any page; asked again and again, BlueMail POSTed to it at the API's rate (BUG-354).</summary>
    public const int MaxOneClickPerHour = 60;

    public async Task<UnsubscribeResult> Handle(UnsubscribeCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        var m = await store.GetMessageAsync(access, c.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
        JsonElement? stored = m.ListUnsubscribe is null ? null : JsonDocument.Parse(m.ListUnsubscribe).RootElement;
        var options = UnsubscribeOptions.Parse(stored?.GetProperty("header").GetString(),
            stored is { } s && s.TryGetProperty("post", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null);
        if (!options.Any)
        {
            throw AppException.BadRequest("no_unsubscribe");
        }

        // RFC 8058 4: one-click only when the List-Unsubscribe(-Post) headers are covered by a valid DKIM signature.
        var vouching = Vouching(m.AuthResults);
        var dkimPass = vouching.Dkim;
        if (options.OneClick && dkimPass)
        {
            await Common.HourlyBudget.TakeAsync(valkey, "unsubscribe", access.TenantId, access.ActorUserId, MaxOneClickPerHour);
            try
            {
                if (await http.PostOneClickUnsubscribeAsync(options.Https!, ct))
                {
                    return new UnsubscribeResult("DONE", null);
                }
            }
            catch (FetchException)
            {
                // fall through to mailto / the page
            }
        }

        // The mail goes from the person's own address, signed with their domain's key: only to a domain that vouched for this message,
        // and with no text of the sender's. A stranger's header named a colleague or the boss and wrote the body (BUG-338).
        if (options.Mailto is { } mailto && ParseMailto(mailto) is ({ } to, var query)
            && Sending.FeedbackProcessor.SpeaksFor(vouching.Domains, to[(to.LastIndexOf('@') + 1)..].ToLowerInvariant())
            && await SubscriberAsync(access, m, ct) is { } subscriber)
        {
            var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == access.ActorUserId, ct);
            var bytes = new MessageBuilder
            {
                From = new MailboxAddress(subscriber.Name, subscriber.Email),
                To = [new MailboxAddress(null, to)],
                Subject = query["subject"] is { Length: > 0 and <= MaxSubjectLength } subject && !subject.Any(char.IsControl) ? subject : "unsubscribe",
                MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
                Date = DateTimeOffset.UtcNow,
                TextBody = "unsubscribe",
            }.ToBytes();
            var domain = subscriber.Email[(subscriber.Email.LastIndexOf('@') + 1)..];
            if (await mail.SendAsync(access.TenantId, user.Id, subscriber.Email, to, await mail.SignAsync(access.TenantId, domain, bytes, ct), false, user.Locale, null, ct))
            {
                return new UnsubscribeResult("DONE", null);
            }
        }

        return options.Https is not null ? new UnsubscribeResult("OPEN_URL", options.Https) : throw AppException.BadRequest("no_unsubscribe");
    }

    /// <summary>
    /// Who unsubscribes by mail: the mailbox the list writes to. A shared mailbox's member sends as the shared mailbox, and only
    /// with "send as"; never from the member's own address (BUG-205).
    /// </summary>
    private async Task<MailboxIdentity.Identity?> SubscriberAsync(MailboxAccess access, MessageView m, CancellationToken ct)
    {
        var identity = await MailboxIdentity.OfAsync(db, access, ct);
        if (identity.Shared)
        {
            return (access.Rights & MailboxRights.SendAs) == 0 ? null : identity;
        }

        // The list knows the address it writes to: asked from the main address, it kept writing to the alias, and learnt the main one (BUG-691).
        var mine = await MailboxIdentity.SelfAddressesAsync(db, access, ct);
        var subscribed = m.To.Concat(m.Cc).Select(a => a.Address).FirstOrDefault(a => mine.Contains(a, StringComparer.OrdinalIgnoreCase));
        return subscribed is null ? identity : identity with { Email = subscribed.ToLowerInvariant() };
    }

    /// <summary>The longest subject of a mailto: URI used (lists put a token there); a longer one is replaced (BUG-338).</summary>
    public const int MaxSubjectLength = 200;

    /// <summary>Domains that vouched for the message (DKIM pass, DMARC pass for the From, SPF pass for MAIL FROM) and whether DKIM passed.</summary>
    internal static (bool Dkim, IReadOnlyCollection<string> Domains) Vouching(string? authResults)
    {
        if (authResults is null)
        {
            return (false, []);
        }

        var root = JsonDocument.Parse(authResults).RootElement;
        var domains = new List<string>();
        var dkim = false;
        if (root.TryGetProperty("dkim", out var d) && d.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in d.EnumerateArray().Where(x => x.TryGetProperty("result", out var r) && r.GetString() == "pass"))
            {
                dkim = true;
                if (x.TryGetProperty("domain", out var dd) && dd.GetString() is { Length: > 0 } domain)
                {
                    domains.Add(domain);
                }
            }
        }

        string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Text("dmarc") == "pass" && Text("fromDomain") is { Length: > 0 } from)
        {
            domains.Add(from);
        }

        if (Text("spf") == "pass" && Text("spfDomain") is { Length: > 0 } spf)
        {
            domains.Add(spf);
        }

        return (dkim, domains);
    }

    /// <summary>mailto: URI (RFC 6068): address and the subject/body fields.</summary>
    public static (string? To, System.Collections.Specialized.NameValueCollection Query) ParseMailto(string uri)
    {
        var rest = uri["mailto:".Length..];
        var q = rest.IndexOf('?', StringComparison.Ordinal);
        var to = Uri.UnescapeDataString(q < 0 ? rest : rest[..q]).Split(',')[0].Trim();
        // "+" is a space in forms, not here (RFC 6068): the list did not know its own token again.
        var query = System.Web.HttpUtility.ParseQueryString(q < 0 ? "" : rest[(q + 1)..].Replace("+", "%2B", StringComparison.Ordinal));
        return (System.Net.Mail.MailAddress.TryCreate(to, out _) ? to : null, query);
    }
}
