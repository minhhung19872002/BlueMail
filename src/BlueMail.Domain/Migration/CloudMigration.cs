using BlueMail.Domain.Common;

namespace BlueMail.Domain.Migration;

public enum MigrationKind { M365, Google }

/// <summary>
/// Read-only access to a cloud mail service for moving an organisation (docs/00 D45): a Microsoft Entra application
/// (client credentials for Microsoft Graph) or a Google service account with domain-wide delegation. The secret (client
/// secret, or the service account's private key) is encrypted with the tenant key and never returned or logged.
/// Field names follow BlueDrive's M365 migration (directoryId, clientId, secretExpiresAt) so BlueAdmin shows one shape.
/// </summary>
public class MigrationConnection : TenantEntity
{
    public MigrationKind Kind { get; set; }
    public string Name { get; set; } = "";

    /// <summary>Microsoft 365: Entra "Directory (tenant) ID" (a GUID).</summary>
    public string? DirectoryId { get; set; }

    /// <summary>Microsoft 365: the application (client) ID; Google: the service account's client ID (from its key).</summary>
    public string? ClientId { get; set; }

    /// <summary>Google: the service account address (client_email of its key).</summary>
    public string? ClientEmail { get; set; }

    /// <summary>Microsoft 365: client secret; Google: the PEM private key. Encrypted with the tenant key.</summary>
    public byte[]? SecretCipher { get; set; }

    public DateTimeOffset? SecretExpiresAt { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }

    /// <summary>JSON of the last check: { signedIn, signInError, canReadUsers, canReadMail, canReadCalendar, canReadContacts, detail }.</summary>
    public string? CheckResult { get; set; }
}

/// <summary>
/// A migration batch: which people of the source move into which BlueMail mailboxes and what is moved. Running it again
/// is an incremental pass: what was moved before is skipped or updated, never copied twice.
/// </summary>
public class MigrationBatch : TenantEntity
{
    public Guid ConnectionId { get; set; }
    public string Name { get; set; } = "";

    /// <summary>MAIL, CALENDAR, CONTACTS, RULES, SIGNATURES.</summary>
    public List<string> Workloads { get; set; } = [];

    /// <summary>Only mail received at or after this moment moves (null: all mail). Calendar, contacts and rules are not limited.</summary>
    public DateTimeOffset? MailSince { get; set; }

    public int Runs { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
}

/// <summary>One person of a batch: the source account (UPN / Google address) and the BlueMail user it moves into.</summary>
public class MigrationBatchUser : ITenantOwned
{
    public long Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BatchId { get; set; }
    public string SourceAddress { get; set; } = "";
    public Guid UserId { get; set; }

    /// <summary>The import job of the latest run for this person.</summary>
    public Guid? LastJobId { get; set; }
}

/// <summary>
/// What a migration created outside the mailbox (events, contacts, filters, signatures), by source id: a later pass
/// updates the item when the source changed (<see cref="Version"/>) and skips it otherwise.
/// </summary>
public class MigratedItem : ITenantOwned
{
    public long Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }

    /// <summary>EVENT, CONTACT, RULE, SIGNATURE.</summary>
    public string Kind { get; set; } = "";

    public string SourceKey { get; set; } = "";
    public Guid TargetId { get; set; }

    /// <summary>The source's change marker (Graph changeKey, Google etag), or a hash of what was taken.</summary>
    public string? Version { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
