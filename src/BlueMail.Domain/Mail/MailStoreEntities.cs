using BlueMail.Domain.Common;

namespace BlueMail.Domain.Mail;

// Mail store schema (PROMPT 2.5 and section 4). Only BlueMail.MailStore writes these tables.

/// <summary>One row per user mailbox or shared mailbox. <see cref="HighestModseq"/> grows on every change.</summary>
public class Mailbox : TenantEntity
{
    /// <summary>User id or shared mailbox id.</summary>
    public Guid OwnerId { get; set; }

    public MailboxOwnerKind OwnerKind { get; set; } = MailboxOwnerKind.User;
    public long HighestModseq { get; set; }

    /// <summary>
    /// Not maintained: usage is recomputed from message sizes by query (PROMPT 2.5, <c>MailboxQuota</c>). Never read it (BUG-221).
    /// </summary>
    [Obsolete("Usage is summed from mail.messages sizes; this column is never written (BUG-221).")]
    public long UsedBytes { get; set; }

    /// <summary>
    /// Set when the owner may not use the mailbox (BlueID took the mail licence away, docs/13 3.4): no web, IMAP or SMTP access;
    /// the mail stays. Null = usable.
    /// </summary>
    public DateTimeOffset? LockedAt { get; set; }

    /// <summary>Why it is locked, e.g. "license_removed".</summary>
    public string? LockReason { get; set; }

    // Mailbox properties, as Exchange keeps them on the mailbox and not on the directory's person (docs/00 D38).

    /// <summary>New mailboxes get 30 GB; administrators change it per mailbox.</summary>
    public const long DefaultQuotaBytes = 30L * 1024 * 1024 * 1024;

    /// <summary>Over it, incoming mail is refused (PROMPT 2.5); 0 = no limit.</summary>
    public long QuotaBytes { get; set; } = DefaultQuotaBytes;

    /// <summary>
    /// Exchange's per-mailbox IMAP switch (Set-CASMailbox -ImapEnabled). A shared mailbox is not opened by mail programs; there it says
    /// whether its members may send with its address from them (P-MAIL-21).
    /// </summary>
    public bool ImapEnabled { get; set; } = true;

    /// <summary>Exchange's Set-CASMailbox -OWAEnabled (P-MAIL-20): off, the owner uses mail programs only. Means nothing for a shared mailbox.</summary>
    public bool WebEnabled { get; set; } = true;

    /// <summary>Sending stopped by the abuse self-lock (bounce/complaint rates, SenderReputation) until an admin lifts it.</summary>
    public DateTimeOffset? SendingLockedAt { get; set; }

    public string? SendingLockReason { get; set; }
}

public enum MailboxOwnerKind { User, Shared }

/// <summary>System label keys. Categories are labels too (hidden from the label list).</summary>
public static class SystemLabels
{
    public const string Inbox = "INBOX";
    public const string Sent = "SENT";
    public const string Drafts = "DRAFTS";
    public const string Spam = "SPAM";
    public const string Trash = "TRASH";
    public const string Starred = "STARRED";
    public const string Important = "IMPORTANT";
    public const string Snoozed = "SNOOZED";
    public const string Scheduled = "SCHEDULED";
    public const string CategoryPrimary = "CATEGORY_PRIMARY";
    public const string CategoryPromotions = "CATEGORY_PROMOTIONS";
    public const string CategorySocial = "CATEGORY_SOCIAL";
    public const string CategoryUpdates = "CATEGORY_UPDATES";
    public const string CategoryForums = "CATEGORY_FORUMS";

    /// <summary>
    /// Every message not in Trash or Spam (docs/00 D51): the store keeps it so (delivery, every change), so IMAP shows "All Mail"
    /// with UIDs of its own. Hidden on the web, in exports and in storage figures.
    /// </summary>
    public const string AllMail = "ALL";

    public static readonly IReadOnlyList<string> All =
    [
        Inbox, Sent, Drafts, Spam, Trash, Starred, Important, Snoozed, Scheduled,
        CategoryPrimary, CategoryPromotions, CategorySocial, CategoryUpdates, CategoryForums, AllMail,
    ];
}

public enum LabelVisibility { Show, Hide, IfUnread }

public class Label : TenantEntity
{
    public Guid MailboxId { get; set; }
    public string? SystemKey { get; set; }
    public string Name { get; set; } = "";
    public Guid? ParentId { get; set; }
    public string? ColorBg { get; set; }
    public string? ColorText { get; set; }
    public LabelVisibility ShowInList { get; set; } = LabelVisibility.Show;
    public bool ShowInMessageList { get; set; } = true;

    /// <summary>IMAP UIDVALIDITY (RFC 3501 2.3.1.1). Changes only if UIDs are ever reassigned.</summary>
    public long UidValidity { get; set; }

    /// <summary>Next IMAP UID; allocated atomically with UPDATE ... RETURNING.</summary>
    public long UidNext { get; set; } = 1;

    public bool ImapSubscribed { get; set; } = true;
}

/// <summary>
/// An IMAP subscription to a name that has no folder (any more): a subscribed folder deleted over IMAP stays on the list,
/// because the server must not drop names from it on its own (RFC 3501 6.3.6); LIST shows it as \NonExistent (RFC 5258).
/// </summary>
public class ImapSubscription : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid MailboxId { get; set; }
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Raw RFC 5322 content on S3, encrypted with the tenant key, deduplicated per tenant by SHA-256.</summary>
public class Blob : ITenantOwned
{
    public Guid TenantId { get; set; }
    public byte[] Sha256 { get; set; } = [];
    public string ObjectKey { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Last time a writer stored or reused this content; blobs unused and unreferenced are collected (BlobRefs).</summary>
    public DateTimeOffset LastUsedAt { get; set; }

    /// <summary>When the S3 object was deleted as unreferenced; the row stays (expunged messages still point to it).</summary>
    public DateTimeOffset? CollectedAt { get; set; }
}

public class Message : TenantEntity
{
    public Guid MailboxId { get; set; }
    public byte[] BlobSha256 { get; set; } = [];
    public Guid ThreadId { get; set; }
    public string? RfcMessageId { get; set; }
    public string? InReplyTo { get; set; }
    public List<string> References { get; set; } = [];
    public string? Subject { get; set; }
    public string? NormalizedSubject { get; set; }
    public string? FromAddr { get; set; }
    public string? FromName { get; set; }
    public string ToAddrs { get; set; } = "[]";
    public string CcAddrs { get; set; } = "[]";
    public string BccAddrs { get; set; } = "[]";
    public string ReplyTo { get; set; } = "[]";

    /// <summary>Envelope recipients that led to this mailbox (lower case): what Gmail calls Delivered-To.</summary>
    public List<string> DeliveredTo { get; set; } = [];

    public DateTimeOffset? SentAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public long Size { get; set; }
    public string? Snippet { get; set; }
    public bool HasAttachments { get; set; }
    public string MimeStructure { get; set; } = "{}";
    public bool Seen { get; set; }
    public bool Flagged { get; set; }
    public bool Answered { get; set; }
    public bool Forwarded { get; set; }
    public bool Draft { get; set; }
    public List<string> Keywords { get; set; } = [];
    public double? SpamScore { get; set; }
    public string? SpamReport { get; set; }
    public string? AuthResults { get; set; }
    public string? ListId { get; set; }
    public string? ListUnsubscribe { get; set; }
    public string? Category { get; set; }
    public bool IsImportant { get; set; }

    /// <summary>The sender's importance (Importance / X-Priority / Priority headers): 1 high, 3 normal, 5 low.</summary>
    public short Priority { get; set; } = 3;

    /// <summary>Disposition-Notification-To (RFC 8098): where the sender asks for a read receipt; null = not asked.</summary>
    public string? MdnTo { get; set; }

    /// <summary>Name of the group that is the first To / Cc item ("Team: a@x;"), for IMAP SORT (RFC 5256 3); null = none.</summary>
    public string? ToGroup { get; set; }

    public string? CcGroup { get; set; }

    /// <summary>Outlook voting buttons offered by the sender (X-BlueMail-Voting); null = none.</summary>
    public List<string>? VotingOptions { get; set; }

    /// <summary>Outlook "Sensitivity" of the message (personal, private, confidential); null = normal.</summary>
    public string? Sensitivity { get; set; }

    /// <summary>Outlook "Expires after" (Expires header, RFC 4021): after this the message shows as expired.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public long Modseq { get; set; }

    /// <summary>Recomputed from compliance.legal_holds in the same transaction as hold changes.</summary>
    public int LegalHoldCount { get; set; }

    public DateTimeOffset? ExpungedAt { get; set; }
}

public class MessageLabel : ITenantOwned
{
    public Guid TenantId { get; set; }
    public Guid MessageId { get; set; }
    public Guid LabelId { get; set; }
    public long ImapUid { get; set; }
    public long Modseq { get; set; }

    /// <summary>IMAP \Deleted in this folder (RFC 3501): per label, like Gmail; EXPUNGE then removes the label.</summary>
    public bool ImapDeleted { get; set; }
}

public class MailThread : TenantEntity
{
    public Guid MailboxId { get; set; }
    public Guid? RootMessageId { get; set; }
    public string? NormalizedSubject { get; set; }
    public DateTimeOffset LastMessageAt { get; set; }
    public bool Muted { get; set; }
}

public enum VirusStatus { Clean, Infected, Suspicious, Unscanned }

public class Attachment : TenantEntity
{
    public Guid MessageId { get; set; }
    public string PartPath { get; set; } = "";
    public string? FileName { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";
    public long Size { get; set; }
    public string? ContentId { get; set; }
    public bool IsInline { get; set; }
    public VirusStatus VirusStatus { get; set; } = VirusStatus.Unscanned;
    public byte[] Sha256 { get; set; } = [];
}

/// <summary>Pruned: a mark (UID 0) that the history of the label before its modseq was deleted (BUG-324).</summary>
public enum LabelChangeKind { Added, Removed, Flags, Pruned }

/// <summary>Change log used by IMAP QRESYNC/VANISHED and incremental web sync.</summary>
public class LabelChange : ITenantOwned
{
    public long Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid LabelId { get; set; }
    public long ImapUid { get; set; }
    public long Modseq { get; set; }
    public LabelChangeKind Change { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>"Always show images from this sender" (PROMPT 6.3), per mailbox, by lower-case address.</summary>
public class TrustedImageSender : TenantEntity
{
    public Guid MailboxId { get; set; }
    public string Address { get; set; } = "";
}
