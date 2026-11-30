using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BlueID.AspNetCore;
using BlueMail.Application.Features.BlueId;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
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

public enum MailLoginFailure { None, Wrong, Locked, Disabled }

/// <summary>
/// Sign-in for IMAP and SMTP submission (PROMPT 8.1): account password (only without two-step verification), app
/// password (always allowed, required with two-step verification) or a BlueID access token (XOAUTH2/OAUTHBEARER).
/// Brute force is limited per account and per IP; every attempt goes to login_events. Whether an open connection may
/// continue is decided by <see cref="StillValidAsync"/> with the same rules as the web (one place, PROMPT 14.9).
/// With BlueID (docs/13 3.5) the passwords are BlueID's: app passwords are checked by BlueID's internal API, tokens are BlueID
/// access tokens for BlueMail's resource, and revocations arrive as events (new stamp, or a mark in Valkey).
/// </summary>
public sealed class MailLoginService(IServiceScopeFactory scopes, ISessionValidator sessions, BmSettings settings, OidcKeys? keys = null, IConnectionMultiplexer? valkey = null,
    BlueIdSettings? blueId = null)
{
    private bool UseBlueId => blueId?.Enabled == true;

    public const int MaxFailuresPerAccount = 10;
    public const int MaxFailuresPerIp = 30;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    private static readonly Lazy<string> DummyHash = new(() => Argon2PasswordHasher.Hash("not-a-real-password"));

    public static string HashAppPassword(string secret) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(secret))));

    /// <summary>App passwords are shown in groups ("abcd efgh ijkl mnop"); spaces and case do not matter.</summary>
    private static string Normalize(string secret) => secret.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();

    public async Task<(MailLogin? Login, MailLoginFailure Failure)> AuthenticateAsync(string user, string secret, bool bearer, LoginProtocol protocol, IPAddress ip,
        CancellationToken ct)
    {
        var name = user.Trim().ToLowerInvariant();
        if (await LockedAsync(name, ip))
        {
            return (null, MailLoginFailure.Locked); // not even checked: no oracle for a password guesser
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var (login, reason) = (UseBlueId, bearer) switch
        {
            (true, true) => await BlueIdBearerAsync(scope.ServiceProvider, db, name, secret, protocol, ct),
            (true, false) => await BlueIdAppPasswordAsync(scope.ServiceProvider, db, name, secret, protocol, ip, ct),
            (false, true) => await BearerAsync(db, name, secret, ct),
            _ => await PasswordAsync(db, name, secret, ct),
        };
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

        if (login is null)
        {
            await CountFailureAsync(name, ip);
            return (null, reason switch { "disabled" => MailLoginFailure.Disabled, "locked" => MailLoginFailure.Locked, _ => MailLoginFailure.Wrong });
        }

        return (login, MailLoginFailure.None);
    }

    private static async Task<(MailLogin?, string)> PasswordAsync(BlueMailDbContext db, string name, string secret, CancellationToken ct)
    {
        var user = await FindAsync(db, name, ct);
        if (user is null)
        {
            Argon2PasswordHasher.Verify(secret, DummyHash.Value); // same cost for unknown users: no timing oracle
            return (null, "unknown_user");
        }

        if (await UsableAsync(db, user, ct) is { } why)
        {
            return (null, why);
        }

        var hash = HashAppPassword(secret);
        var app = await db.AppPasswords.IgnoreQueryFilters()
            .Where(a => a.UserId == user.Id && a.RevokedAt == null && a.DeletedAt == null && a.SecretHash == hash).FirstOrDefaultAsync(ct);
        if (app is not null)
        {
            app.LastUsedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return (new MailLogin(user.Id, user.TenantId, user.PrimaryEmail, user.SecurityStamp ?? "", app.Id, null), "");
        }

        // The account password works only while two-step verification is off (PROMPT 8.1: app passwords are required then).
        if (user.TwoFactorEnabled)
        {
            return (null, "app_password_required");
        }

        return user.PasswordHash is { } phc && Argon2PasswordHasher.Verify(secret, phc)
            ? (new MailLogin(user.Id, user.TenantId, user.PrimaryEmail, user.SecurityStamp ?? "", null, null), "")
            : (null, "wrong_password");
    }

    private async Task<(MailLogin?, string)> BearerAsync(BlueMailDbContext db, string name, string token, CancellationToken ct)
    {
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = settings.IdentityUrl + "/",
            ValidAudience = OidcKeys.ApiAudience,
            IssuerSigningKey = (keys ?? throw new InvalidOperationException("Embedded sign-in needs OidcKeys")).Signing,
            ValidTypes = ["at+jwt", "JWT"],
            ClockSkew = TimeSpan.FromSeconds(30),
        });
        if (!result.IsValid
            || !Guid.TryParse(result.ClaimsIdentity.FindFirst("sub")?.Value, out var userId)
            || !Guid.TryParse(result.ClaimsIdentity.FindFirst(OidcKeys.SessionClaim)?.Value, out var sessionId)
            || result.ClaimsIdentity.FindFirst(OidcKeys.StampClaim)?.Value is not { } stamp)
        {
            return (null, "invalid_token");
        }

        var state = await sessions.ValidateAsync(userId, sessionId, stamp, ct);
        if (!state.IsValid)
        {
            return (null, "session_" + state.Rejection.ToString().ToLowerInvariant());
        }

        // The SASL user (if given) must be the token's user.
        if (name.Length > 0 && !name.Equals(state.PrimaryEmail, StringComparison.OrdinalIgnoreCase))
        {
            return (null, "token_user_mismatch");
        }

        var user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == userId, ct);
        return await UsableAsync(db, user, ct) is { } why ? (null, why) : (new MailLogin(user.Id, user.TenantId, user.PrimaryEmail, stamp, null, sessionId), "");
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
        catch (HttpRequestException)
        {
            return (null, "blueid_unreachable"); // fail closed: no offline sign-in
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
        var metadata = await options.ConfigurationManager!.GetConfigurationAsync(ct);
        var parameters = options.TokenValidationParameters.Clone();
        parameters.IssuerSigningKeys = metadata.SigningKeys;
        parameters.ValidIssuer ??= metadata.Issuer;
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || jwt.TryGetPayloadValue<string>("idtyp", out var idtyp) && idtyp == "app")
        {
            return (null, "invalid_token");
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

        // Signed in before the person's last revocation (the stamp changed after the token was issued)? The API's revocation list
        // lives in the API process; here the stamp and the session marks decide (contract 7.5).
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

    private static Task<User?> FindAsync(BlueMailDbContext db, string name, CancellationToken ct) =>
        db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.DeletedAt == null && (u.PrimaryEmail == name
            || db.UserAliases.IgnoreQueryFilters().Any(a => a.UserId == u.Id && a.Email == name && a.DeletedAt == null)), ct);

    /// <summary>Null when the account may use mail programs, otherwise why not.</summary>
    private static async Task<string?> UsableAsync(BlueMailDbContext db, User user, CancellationToken ct)
    {
        if (user.Status != UserStatus.Active || user.DeletedAt is not null)
        {
            return "disabled";
        }

        if (!user.ImapEnabled)
        {
            return "disabled"; // administrator turned off IMAP/SMTP for this user (PROMPT 7.3)
        }

        if (await db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == user.TenantId && m.OwnerId == user.Id
                && m.OwnerKind == MailboxOwnerKind.User && m.LockedAt != null && m.DeletedAt == null, ct))
        {
            return "disabled"; // BlueID took the mail licence away (docs/13 3.4)
        }

        var tenant = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == user.TenantId).Select(t => t.Status).FirstAsync(ct);
        return tenant == TenantStatus.Active ? null : "disabled";
    }

    /// <summary>
    /// Whether an open IMAP/SMTP connection may go on: same checks as at sign-in (user, tenant, IMAP access, security
    /// stamp, app password not revoked, web session not revoked for token logins).
    /// </summary>
    public async Task<bool> StillValidAsync(MailLogin login, CancellationToken ct)
    {
        if (UseBlueId)
        {
            return await StillValidWithBlueIdAsync(login, ct);
        }

        if (login.SessionId is { } sid)
        {
            if (!(await sessions.ValidateAsync(login.UserId, sid, login.SecurityStamp, ct)).IsValid)
            {
                return false;
            }
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == login.UserId, ct);
        if (user is null || await UsableAsync(db, user, ct) is not null || (login.SessionId is null && user.SecurityStamp != login.SecurityStamp))
        {
            return false;
        }

        return login.AppPasswordId is not { } app
               || await db.AppPasswords.IgnoreQueryFilters().AnyAsync(a => a.Id == app && a.RevokedAt == null && a.DeletedAt == null, ct);
    }

    private async Task<bool> StillValidWithBlueIdAsync(MailLogin login, CancellationToken ct)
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
        var a = await db.StringGetAsync("bm:authfail:u:" + name);
        var i = await db.StringGetAsync("bm:authfail:ip:" + ip);
        return (a.TryParse(out long na) && na >= MaxFailuresPerAccount) || (i.TryParse(out long ni) && ni >= MaxFailuresPerIp);
    }

    private async Task CountFailureAsync(string name, IPAddress ip)
    {
        if (valkey is null)
        {
            return;
        }

        var db = valkey.GetDatabase();
        foreach (var key in new[] { "bm:authfail:u:" + name, "bm:authfail:ip:" + ip })
        {
            if (await db.StringIncrementAsync(key) == 1)
            {
                await db.KeyExpireAsync(key, FailureWindow);
            }
        }
    }
}
