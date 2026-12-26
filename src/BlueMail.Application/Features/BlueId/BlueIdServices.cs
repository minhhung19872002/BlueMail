using BlueID.AspNetCore;
using BlueMail.Infrastructure.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BlueMail.Application.Features.BlueId;

/// <summary>The BlueID client for every BlueMail process that needs it (API, IMAP, SMTP submission): docs/13 3.3.</summary>
public static class BlueIdServices
{
    public static IServiceCollection AddBlueMailBlueId(this IServiceCollection services, BlueIdSettings blueId)
    {
        services.AddSingleton(blueId);
        // Before AddBlueId (it adds its in-memory store only when none is there): every process reads the same revocations (BUG-357).
        services.AddSingleton<IBlueIdRevocations, SharedBlueIdRevocations>();
        services.AddSingleton<IBlueIdEventStore, SharedBlueIdEventStore>(); // events handled before a restart stay handled (BUG-431)
        services.AddBlueId(o =>
        {
            o.Issuer = blueId.Issuer;
            o.Resource = blueId.Resource;
            o.ClientId = blueId.ClientId;
            o.KeyId = blueId.KeyId;
            o.PrivateKeyPem = blueId.PrivateKeyPem;
            o.EventBearerToken = blueId.EventBearerToken;
            // Longer than the web cookie (14 days), which is checked against them too; the package forgot them after 75 minutes (BUG-671).
            o.RevocationRetention = TimeSpan.FromDays(31);
            o.BackchannelHandler = BlueIdHttp.CreateHandler(blueId);
        });
        services.AddMemoryCache();
        services.AddSingleton<BlueIdMailRevocations>();
        // The mirror gives a domain that arrives its DKIM key (BUG-123); IMAP has no sending core, so bring it here (BUG-131).
        services.TryAddScoped<Sending.DkimKeyService>();
        services.AddScoped<BlueIdDirectoryMirror>();
        services.AddScoped<BlueIdDirectorySync>();
        services.AddScoped<BlueMail.MailStore.IAddressDirectory, BlueIdAddressDirectory>(); // MX and internal delivery (docs/13 3.5)
        services.AddScoped<IExternalLegalHold, BlueIdLegalHolds>();
        services.AddScoped<BlueIdMailReturns>();
        return services;
    }
}

/// <summary>
/// What open IMAP/SMTP connections check besides the security stamp (contract 7.5): app passwords and BlueID sessions that were
/// revoked one by one. The API process receives the events; the mail-program processes read the marks from Valkey.
/// </summary>
public sealed class BlueIdMailRevocations(IConnectionMultiplexer? valkey = null)
{
    /// <summary>Longer than any mail connection lasts; a new sign-in with a revoked app password is refused by BlueID itself.</summary>
    public static readonly TimeSpan AppPasswordMark = TimeSpan.FromDays(30);

    /// <summary>Contract 7.5: at least the longest access token lifetime (60 minutes); here longer than a signed content link lives (BUG-218).</summary>
    public static readonly TimeSpan SessionMark = BlueMail.Infrastructure.Security.SignedUrls.Lifetime + TimeSpan.FromMinutes(10);

    private static RedisKey AppKey(Guid id) => "bm:bid:app-revoked:" + id.ToString("N");

    private static RedisKey SidKey(Guid id) => "bm:bid:sid-revoked:" + id.ToString("N");

    public Task RevokeAppPasswordAsync(Guid id) => valkey?.GetDatabase().StringSetAsync(AppKey(id), "1", AppPasswordMark) ?? Task.CompletedTask;

    public async Task RevokeSessionsAsync(IEnumerable<Guid> ids)
    {
        if (valkey is null)
        {
            return;
        }

        foreach (var id in ids)
        {
            await valkey.GetDatabase().StringSetAsync(SidKey(id), "1", SessionMark);
        }
    }

    public async Task<bool> IsAppPasswordRevokedAsync(Guid id) => valkey is not null && await valkey.GetDatabase().KeyExistsAsync(AppKey(id));

    public async Task<bool> IsSessionRevokedAsync(Guid id) => valkey is not null && await valkey.GetDatabase().KeyExistsAsync(SidKey(id));
}

/// <summary>
/// The package's revocations (contract 7.5: a user's tokens issued at or before an event, a session's, a suspended tenant's) kept in
/// Valkey as well as this process's memory: the API process receives the events, IMAP and SMTP submission check bearer sign-ins
/// against them, and a restart of the API (every deployment) forgets nothing (BUG-357). When Valkey cannot be reached, this process's
/// own memory answers, as before: the API keeps working (it is built to, see ActivityRecorder) and refuses what it was told itself.
/// </summary>
public sealed class SharedBlueIdRevocations(Microsoft.Extensions.Options.IOptions<BlueIdOptions> options,
    Microsoft.Extensions.Logging.ILogger<SharedBlueIdRevocations>? log = null, IConnectionMultiplexer? valkey = null) : IBlueIdRevocations
{
    private readonly InMemoryRevocations _local = new(options, TimeProvider.System);

    /// <summary>At least an hour: BlueID's access tokens live 15 minutes, its longest 60 (contract 7.5).</summary>
    private TimeSpan Retention => options.Value.RevocationRetention > TimeSpan.FromHours(1) ? options.Value.RevocationRetention : TimeSpan.FromHours(1);

    private static RedisKey UserKey(string sub) => "bm:bid:rev:user:" + sub;

    private static RedisKey SessionKey(string sid) => "bm:bid:rev:sid:" + sid;

    private static RedisKey TenantKey(string tid) => "bm:bid:rev:tenant:" + tid;

    // A user revocation never weakens: an older event does not replace a newer one.
    private const string KeepNewest = """
        local old = redis.call('GET', KEYS[1])
        if old and tonumber(string.match(old, '^%-?%d+')) >= tonumber(ARGV[1]) then return 0 end
        redis.call('SET', KEYS[1], ARGV[1] .. ':' .. ARGV[2], 'EX', ARGV[3])
        return 1
        """;

    private static string Value(DateTimeOffset toe, string reason) => toe.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + reason;

    private static Revocation? Parse(RedisValue v)
    {
        if (v.IsNullOrEmpty)
        {
            return null;
        }

        var text = v.ToString();
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && long.TryParse(text.AsSpan(0, colon), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var toe)
            ? new Revocation(text[(colon + 1)..], DateTimeOffset.FromUnixTimeSeconds(toe))
            : null;
    }

    /// <summary>Writes to Valkey; a failure is logged (this process still knows it, other processes learn the stamp change).</summary>
    private async Task ShareAsync(Func<IDatabase, Task> write)
    {
        if (valkey is null)
        {
            return;
        }

        try
        {
            await write(valkey.GetDatabase());
        }
        catch (RedisException e)
        {
            log?.LogError(e, "A BlueID revocation could not be shared through Valkey; this process keeps it");
        }
    }

    public async Task RevokeUserAsync(string tid, string sub, DateTimeOffset toe, string reason, CancellationToken ct)
    {
        await _local.RevokeUserAsync(tid, sub, toe, reason, ct);
        await ShareAsync(db => db.ScriptEvaluateAsync(KeepNewest, [UserKey(sub)], [toe.ToUnixTimeSeconds(), reason, (long)Retention.TotalSeconds]));
    }

    public async Task RevokeSessionsAsync(IEnumerable<string> sids, DateTimeOffset toe, string reason, CancellationToken ct)
    {
        var list = sids.ToList();
        await _local.RevokeSessionsAsync(list, toe, reason, ct);
        await ShareAsync(async db =>
        {
            foreach (var sid in list)
            {
                await db.StringSetAsync(SessionKey(sid), Value(toe, reason), Retention);
            }
        });
    }

    public async Task SuspendTenantAsync(string tid, DateTimeOffset toe, CancellationToken ct)
    {
        await _local.SuspendTenantAsync(tid, toe, ct);
        await ShareAsync(db => db.StringSetAsync(TenantKey(tid), Value(toe, "tenant_suspended"))); // kept until resumed
    }

    public async Task ResumeTenantAsync(string tid, CancellationToken ct)
    {
        await _local.ResumeTenantAsync(tid, ct);
        await ShareAsync(db => db.KeyDeleteAsync(TenantKey(tid)));
    }

    public async Task<Revocation?> CheckAsync(System.Security.Claims.ClaimsPrincipal token, CancellationToken ct)
    {
        if (await _local.CheckAsync(token, ct) is { } here)
        {
            return here;
        }

        if (valkey is null)
        {
            return null;
        }

        var tid = token.FindFirst("tid")?.Value;
        var sid = token.FindFirst("sid")?.Value;
        var sub = token.FindFirst("sub")?.Value;
        var list = new List<RedisKey>(3);
        if (tid is not null)
        {
            list.Add(TenantKey(tid));
        }

        if (sid is not null)
        {
            list.Add(SessionKey(sid));
        }

        if (sub is not null)
        {
            list.Add(UserKey(sub));
        }

        if (list.Count == 0)
        {
            return null;
        }

        RedisValue[] values;
        try
        {
            values = await valkey.GetDatabase().StringGetAsync(list.ToArray());
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            log?.LogWarning(e, "BlueID revocations in Valkey cannot be read now; this process's own are used");
            return null;
        }

        var i = 0;
        var tenant = tid is null ? null : Parse(values[i++]);
        var session = sid is null ? null : Parse(values[i++]);
        var user = sub is null ? null : Parse(values[i]);
        if (tenant is not null)
        {
            return tenant;
        }

        if (session is not null)
        {
            return session;
        }

        // Tokens issued at or before the event's time are refused (contract 7.5).
        return user is not null && long.TryParse(token.FindFirst("iat")?.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var iat)
               && DateTimeOffset.FromUnixTimeSeconds(iat) <= user.Toe
            ? user
            : null;
    }
}

/// <summary>
/// Which BlueID events were handled (their jti) and each subject's last bid_seq, in Valkey as well as in memory: only in memory, a
/// restart forgot both, and an old signed event (a tenant resumed, before it was suspended again) was accepted once more (BUG-431).
/// When Valkey cannot be reached this process's own memory answers, as for <see cref="SharedBlueIdRevocations"/>.
/// </summary>
public sealed class SharedBlueIdEventStore(Microsoft.Extensions.Logging.ILogger<SharedBlueIdEventStore>? log = null, IConnectionMultiplexer? valkey = null) : IBlueIdEventStore
{
    /// <summary>The contract asks for at least 7 days.</summary>
    private static readonly TimeSpan JtiKept = TimeSpan.FromDays(8);

    /// <summary>Renewed by every event of the subject. Not for ever: a BlueID restored from a backup counts from a lower number again.</summary>
    private static readonly TimeSpan SeqKept = TimeSpan.FromDays(30);

    private readonly InMemoryEventStore _local = new(TimeProvider.System);

    private static RedisKey JtiKey(string jti) => "bm:bid:event:" + jti;

    private static RedisKey SeqKey(string type, string id) => "bm:bid:seq:" + type + ":" + id;

    private const string Raise = """
        local old = redis.call('GET', KEYS[1])
        local seq = ARGV[1]
        if old and tonumber(old) > tonumber(seq) then seq = old end
        redis.call('SET', KEYS[1], seq, 'EX', ARGV[2])
        return 1
        """;

    private async Task<T> SharedAsync<T>(Func<IDatabase, Task<T>> ask, T otherwise)
    {
        if (valkey is null)
        {
            return otherwise;
        }

        try
        {
            return await ask(valkey.GetDatabase());
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            log?.LogWarning(e, "BlueID event marks in Valkey cannot be reached now; this process's own are used");
            return otherwise;
        }
    }

    public async Task<bool> SeenAsync(string jti, CancellationToken ct) =>
        await _local.SeenAsync(jti, ct) || await SharedAsync(db => db.KeyExistsAsync(JtiKey(jti)), false);

    public async Task<long> LastSeqAsync(string subjectType, string subjectId, CancellationToken ct) =>
        Math.Max(await _local.LastSeqAsync(subjectType, subjectId, ct),
            await SharedAsync(async db => (long?)await db.StringGetAsync(SeqKey(subjectType, subjectId)) ?? 0, 0L));

    public async Task MarkAsync(string jti, string subjectType, string subjectId, long seq, CancellationToken ct)
    {
        await _local.MarkAsync(jti, subjectType, subjectId, seq, ct);
        await SharedAsync(async db =>
        {
            await db.ScriptEvaluateAsync(Raise, [SeqKey(subjectType, subjectId)], [seq, (long)SeqKept.TotalSeconds]);
            return await db.StringSetAsync(JtiKey(jti), "1", JtiKept);
        }, false);
    }
}

/// <summary>BlueID contract 5.3: a support session's token (an operator signed in as the person) carries <c>act</c> with <c>bid_support = true</c>.</summary>
public static class BlueIdSupportSessions
{
    public static bool Is(System.Security.Claims.ClaimsPrincipal p)
    {
        if (p.FindFirst("act")?.Value is not { Length: > 0 } act)
        {
            return false;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(act);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && doc.RootElement.TryGetProperty("bid_support", out var s)
                   && s.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException)
        {
            return true; // unreadable: treated as the more limited kind
        }
    }
}
