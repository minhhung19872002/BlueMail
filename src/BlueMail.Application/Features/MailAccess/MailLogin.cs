using System.Net;
using BlueID.AspNetCore;
using BlueMail.Application.Features.BlueId;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Net;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

namespace BlueMail.Application.Features.MailAccess;

/// <summary>An authenticated mail-protocol login: who, and what to re-check while the connection stays open.</summary>
public sealed record MailLogin(Guid UserId, Guid TenantId, string Email, string SecurityStamp, Guid? AppPasswordId, Guid? SessionId);

/// <summary><see cref="Unavailable"/>: BlueID could not be asked; a temporary failure, not counted as a wrong guess (BUG-115).</summary>
public enum MailLoginFailure { None, Wrong, Locked, Disabled, Unavailable }

/// <summary>
/// Sign-in for IMAP and SMTP submission (PROMPT 8.1, docs/13 3.5): a BlueID app password (checked by BlueID's internal API) or a
/// BlueID access token for BlueMail's resource (XOAUTH2/OAUTHBEARER). Account passwords never reach BlueMail. Brute force is
/// limited per account and per IP; every attempt goes to login_events. Whether an open connection may continue is decided by
/// <see cref="StillValidAsync"/>: revocations arrive as BlueID events (a new stamp, or a mark in Valkey).
/// </summary>
public sealed class MailLoginService(IServiceScopeFactory scopes, IConnectionMultiplexer? valkey = null)
{
    public const int MaxFailuresPerAccount = 10;
    public const string BlueIdUnreachable = "blueid_unreachable";
    public const int MaxFailuresPerIp = 30;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The longest name that can be an account (an address, RFC 5321 4.5.3.1.3). A longer one is refused unasked and counted for
    /// the network only: every failure wrote two Valkey keys holding the whole name, so a guesser sending names of kilobytes
    /// filled the shared Valkey (512 MB, volatile-ttl), and then the shortest-lived keys, the failure counters, were evicted (BUG-331).
    /// </summary>
    public const int MaxNameLength = 254;

    /// <summary>How long a network where the person signed in stays theirs (its own failure count, BUG-187).</summary>
    public static readonly TimeSpan FamiliarFor = TimeSpan.FromDays(30);

    public async Task<(MailLogin? Login, MailLoginFailure Failure)> AuthenticateAsync(string user, string secret, bool bearer, LoginProtocol protocol, IPAddress ip,
        CancellationToken ct)
    {
        var name = user.Trim().ToLowerInvariant();
        // Also a control character: PostgreSQL refuses U+0000, which ended the sign-in before the guess was counted (BUG-491).
        if (name.Length > MaxNameLength || name.Any(char.IsControl))
        {
            if (await LockedAsync("", ip))
            {
                return (null, MailLoginFailure.Locked);
            }

            await CountFailureAsync("", ip);
            return (null, MailLoginFailure.Wrong);
        }

        if (await LockedAsync(name, ip))
        {
            return (null, MailLoginFailure.Locked); // not even checked: no oracle for a password guesser
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var (login, reason) = bearer
            ? await BlueIdBearerAsync(scope.ServiceProvider, db, name, secret, protocol, ct)
            : await BlueIdAppPasswordAsync(scope.ServiceProvider, db, name, secret, protocol, ip, ct);
        var target = login?.UserId ?? await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == name).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        var tenant = login?.TenantId ?? await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == name).Select(u => (Guid?)u.TenantId).FirstOrDefaultAsync(ct);
        if (tenant is { } t)
        {
            db.LoginEvents.Add(new LoginEvent
            {
                TenantId = t, UserId = target, Protocol = protocol, Ip = ip.ToString(), Result = login is null ? LoginResult.Failure : LoginResult.Success,
                Reason = login is null ? reason : (bearer ? "token" : login.AppPasswordId is null ? "password" : "app_password"), OccurredAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }

        if (login is null && reason == BlueIdUnreachable)
        {
            return (null, MailLoginFailure.Unavailable); // fail closed, but the person's password was not wrong
        }

        if (login is null)
        {
            await CountFailureAsync(name, ip);
            return (null, reason switch { "disabled" => MailLoginFailure.Disabled, "locked" => MailLoginFailure.Locked, _ => MailLoginFailure.Wrong });
        }

        if (valkey is not null)
        {
            await valkey.GetDatabase().StringSetAsync(FamiliarKey(name, ip), 1, FamiliarFor);
            await ActivatorUtilities.CreateInstance<AdminCenter.ActivityRecorder>(scope.ServiceProvider, valkey).RecordAsync(login.TenantId, login.UserId, protocol);
        }

        return (login, MailLoginFailure.None);
    }

    /// <summary>Contract 13 / BlueID docs/11: the app password belongs to BlueID and works only for BlueMail's resource.</summary>
    private static async Task<(MailLogin?, string)> BlueIdAppPasswordAsync(IServiceProvider sp, BlueMailDbContext db, string name, string secret, LoginProtocol protocol,
        IPAddress ip, CancellationToken ct)
    {
        AppPasswordResult result;
        try
        {
            result = await sp.GetRequiredService<IBlueIdAppPasswords>().VerifyAsync(name, secret, ip.ToString(), ProtocolName(protocol), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (null, BlueIdUnreachable); // fail closed: no offline sign-in (also when BlueID's discovery or token fails)
        }

        if (!result.Valid || result.Sub is null || result.Tid is null)
        {
            return (null, result.Reason is "locked" ? "locked" : result.Reason is "disabled_by_policy" or "blocked_by_policy" ? "disabled" : "wrong_password");
        }

        var user = await KnownAsync(db, result.Sub, result.Tid, ct);
        if (user is null)
        {
            return (null, "unknown_user"); // not in the directory copy yet (docs/13 8: first web sign-in or user.created; R5)
        }

        if (await UsableAsync(db, user, ct) is { } why)
        {
            return (null, why);
        }

        var app = result.AppPasswordId is { } a ? BlueIdKeys.Of(a) : (Guid?)null;
        return (new MailLogin(user.Id, user.TenantId, user.PrimaryEmail, user.SecurityStamp ?? "", app ?? Guid.Empty, null), "");
    }

    /// <summary>XOAUTH2/OAUTHBEARER with a BlueID access token for BlueMail's resource, checked like the API does.</summary>
    private static async Task<(MailLogin?, string)> BlueIdBearerAsync(IServiceProvider sp, BlueMailDbContext db, string name, string token, LoginProtocol protocol,
        CancellationToken ct)
    {
        var options = sp.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(BlueIdDefaults.Scheme);
        Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration metadata;
        try
        {
            metadata = await options.ConfigurationManager!.GetConfigurationAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (null, BlueIdUnreachable); // BlueID's keys cannot be read now
        }
        var parameters = options.TokenValidationParameters.Clone();
        parameters.IssuerSigningKeys = metadata.SigningKeys;
        parameters.ValidIssuer ??= metadata.Issuer;
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || jwt.TryGetPayloadValue<string>("idtyp", out var idtyp) && idtyp == "app")
        {
            return (null, "invalid_token");
        }

        if (BlueId.BlueIdSupportSessions.Is(new System.Security.Claims.ClaimsPrincipal(result.ClaimsIdentity)))
        {
            return (null, "support_session"); // an operator signed in as the person reads on the web only (BUG-358)
        }

        var scopes = jwt.TryGetPayloadValue<string>("scp", out var scp) ? scp.Split(' ') : [];
        if (!scopes.Contains(protocol == LoginProtocol.Imap ? "mail.read" : "mail.send"))
        {
            return (null, "insufficient_scope");
        }

        if (!jwt.TryGetPayloadValue<string>("sub", out var sub) || !jwt.TryGetPayloadValue<string>("tid", out var tid) || await KnownAsync(db, sub, tid, ct) is not { } user)
        {
            return (null, "unknown_user");
        }

        if (name.Length > 0 && !name.Equals(user.PrimaryEmail, StringComparison.OrdinalIgnoreCase))
        {
            return (null, "token_user_mismatch");
        }

        // Issued before the person's last revocation (password change, every session ended), its session's, or the tenant's? The
        // revocations the API checks, shared in Valkey (contract 7.5): open connections end on the stamp, new sign-ins here (BUG-357).
        if (await sp.GetRequiredService<BlueID.AspNetCore.IBlueIdRevocations>().CheckAsync(new System.Security.Claims.ClaimsPrincipal(result.ClaimsIdentity), ct) is not null)
        {
            return (null, "token_revoked");
        }

        var sid = jwt.TryGetPayloadValue<string>("sid", out var s) ? BlueIdKeys.Of(s) : (Guid?)null;
        if (sid is { } id && await sp.GetRequiredService<BlueIdMailRevocations>().IsSessionRevokedAsync(id))
        {
            return (null, "session_revoked");
        }

        return await UsableAsync(db, user, ct) is { } why ? (null, why) : (new MailLogin(user.Id, user.TenantId, user.PrimaryEmail, user.SecurityStamp ?? "", null, sid), "");
    }

    private static Task<User?> KnownAsync(BlueMailDbContext db, string sub, string tid, CancellationToken ct)
    {
        var userId = BlueIdKeys.Of(sub);
        var tenantId = BlueIdKeys.Of(tid);
        return db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId && u.DeletedAt == null, ct);
    }

    private static string ProtocolName(LoginProtocol protocol) => protocol == LoginProtocol.Imap ? "imap" : "smtp";

    /// <summary>Null when the account may use mail programs, otherwise why not.</summary>
    private static async Task<string?> UsableAsync(BlueMailDbContext db, User user, CancellationToken ct)
    {
        if (user.Status != UserStatus.Active || user.DeletedAt is not null)
        {
            return "disabled";
        }

        // BlueID took the mail licence away (docs/13 3.4), or an administrator turned off IMAP/SMTP for this mailbox (PROMPT 7.3).
        if (await db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == user.TenantId && m.OwnerId == user.Id
                && m.OwnerKind == MailboxOwnerKind.User && (m.LockedAt != null || !m.ImapEnabled) && m.DeletedAt == null, ct))
        {
            return "disabled";
        }

        var tenant = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == user.TenantId).Select(t => t.Status).FirstAsync(ct);
        // Only a suspended tenant is closed; a trial one works as on the web, for sending and for receiving (BUG-246).
        return tenant == TenantStatus.Suspended ? "disabled" : null;
    }

    /// <summary>
    /// The person uses their mail with this program today too: a connection stays open for days, and only the day of its sign-in counted,
    /// so a person at a mail program all week looked inactive in the reports (BUG-756).
    /// </summary>
    public async Task StillUsedAsync(MailLogin login, LoginProtocol protocol)
    {
        if (valkey is not null)
        {
            await using var scope = scopes.CreateAsyncScope();
            await ActivatorUtilities.CreateInstance<AdminCenter.ActivityRecorder>(scope.ServiceProvider, valkey).RecordAsync(login.TenantId, login.UserId, protocol);
        }
    }

    /// <summary>
    /// Whether an open IMAP/SMTP connection may go on: same checks as at sign-in (user, tenant, IMAP access, mailbox not locked),
    /// plus BlueID's revocations since: the person's stamp (disable, delete, password change, all sessions), the app password,
    /// the BlueID session of a token login.
    /// </summary>
    public async Task<bool> StillValidAsync(MailLogin login, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var marks = scope.ServiceProvider.GetRequiredService<BlueIdMailRevocations>();
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == login.UserId, ct);
        if (user is null || user.SecurityStamp != login.SecurityStamp || await UsableAsync(db, user, ct) is not null)
        {
            return false;
        }

        if (login.AppPasswordId is { } app && app != Guid.Empty && await marks.IsAppPasswordRevokedAsync(app))
        {
            return false;
        }

        return login.SessionId is not { } sid || !await marks.IsSessionRevokedAsync(sid);
    }

    /// <summary>Raised by user suspension, password change, app password revocation (the same Valkey channel as the web).</summary>
    public void OnUserInvalidated(Action<Guid> handler)
    {
        valkey?.GetSubscriber().Subscribe(RedisChannel.Literal(SessionValidator.Channel), (_, value) =>
        {
            if (Guid.TryParse(value.ToString(), out var id))
            {
                handler(id);
            }
        });
    }

    private async Task<bool> LockedAsync(string name, IPAddress ip)
    {
        if (valkey is null)
        {
            return false;
        }

        var db = valkey.GetDatabase();
        var i = await db.StringGetAsync("bm:authfail:ip:" + ClientNetwork.Of(ip)); // a /64 guesses as one client (BUG-178)
        if (i.TryParse(out long ni) && ni >= MaxFailuresPerIp)
        {
            return true;
        }

        if (name.Length == 0)
        {
            return false; // no account (BUG-331)
        }

        // The account's count holds every network but the person's own: there it has a count of its own, so guesses from
        // elsewhere cannot keep them out (BUG-187), and guesses from there still stop at the same number.
        var familiar = await db.KeyExistsAsync(FamiliarKey(name, ip));
        var a = await db.StringGetAsync(familiar ? "bm:authfail:u:" + name + ":" + ClientNetwork.Of(ip) : "bm:authfail:u:" + name);
        return a.TryParse(out long na) && na >= MaxFailuresPerAccount;
    }

    private static string FamiliarKey(string name, IPAddress ip) => "bm:authok:" + name + ":" + ClientNetwork.Of(ip);

    private async Task CountFailureAsync(string name, IPAddress ip)
    {
        if (valkey is null)
        {
            return;
        }

        var db = valkey.GetDatabase();
        string[] keys = name.Length == 0
            ? ["bm:authfail:ip:" + ClientNetwork.Of(ip)]
            : ["bm:authfail:u:" + name, "bm:authfail:u:" + name + ":" + ClientNetwork.Of(ip), "bm:authfail:ip:" + ClientNetwork.Of(ip)];
        foreach (var key in keys)
        {
            if (await db.StringIncrementAsync(key) == 1)
            {
                await db.KeyExpireAsync(key, FailureWindow);
            }
        }
    }
}
