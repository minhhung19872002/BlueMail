using StackExchange.Redis;

namespace BlueMail.Infrastructure.Security;

public enum SessionRejection { None, UnknownSession, SessionRevoked, UserNotActive, TenantSuspended, StampChanged }

/// <summary>Who is calling, as the API's BlueID authentication established it for one request (docs/13 3.3).</summary>
public sealed record SessionState(Guid UserId, Guid TenantId, string PrimaryEmail, bool IsTenantAdmin, bool IsPlatformAdmin,
    string? Locale, string? TimeZone, string? TenantLocale, SessionRejection Rejection, Guid? ActorUserId = null,
    IReadOnlySet<string>? GrantedPermissions = null)
{
    /// <summary>Permissions from the roles BlueID grants on BlueMail's resource (docs/13 3.6, R8).</summary>
    public IReadOnlySet<string>? Granted => GrantedPermissions;

    public bool IsValid => Rejection == SessionRejection.None;
}

/// <summary>
/// Tells every BlueMail process at once that a person's access changed (a BlueID revocation, a locked mailbox): open IMAP/SMTP
/// connections re-check through the Valkey channel <see cref="SessionValidator.Channel"/> (PROMPT 8.1, docs/13 3.5).
/// </summary>
public interface ISessionValidator
{
    Task InvalidateUserAsync(Guid userId);
}

public sealed class SessionValidator(IConnectionMultiplexer? valkey = null) : ISessionValidator
{
    public const string Channel = "bm:invalidate-user";

    public async Task InvalidateUserAsync(Guid userId)
    {
        if (valkey is not null)
        {
            await valkey.GetSubscriber().PublishAsync(RedisChannel.Literal(Channel), userId.ToString("D"));
        }
    }
}
