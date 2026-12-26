using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueMail.Application.Features.Mail;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.Application.Features.Sending;

public sealed record DraftAddress(string? Name, string Address);

/// <summary>An attachment of a draft: an upload, or a part of an existing message (forwarding).</summary>
public sealed record DraftAttachment(string Kind, Guid? UploadId, Guid? MessageId, string? PartPath, string FileName, string ContentType, long Size,
    bool Inline = false)
{
    /// <summary>
    /// How the text refers to this picture (cid: URL without the scheme, and the Content-ID it gets): an upload, or a picture in the
    /// text of the message answered or forwarded. Null when it is not a picture of the text.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PictureId => !Inline ? null : this switch
    {
        { Kind: "upload", UploadId: { } u } => $"{u:N}@upload",
        { Kind: "part", MessageId: { } m, PartPath: { } p } => PartPictureId(m, p),
        _ => null,
    };

    public static string PartPictureId(Guid message, string part) => $"{message:N}.{part}@part";

    /// <summary>
    /// A picture taken out of the text is not sent. It stayed in the draft's list, which shows no pictures, and went to the
    /// recipient all the same: a picture put in by mistake, deleted, arrived (BUG-667).
    /// </summary>
    public bool GoesWith(string html) => PictureId is not { } id || html.Contains("cid:" + id, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A BlueDrive file sent as a link (docs/16 D3): recipients get <see cref="Role"/> ("view" or "edit") on it when the message is sent.</summary>
public sealed record DraftDriveLink(string Id, string Name, string WebUrl, string Role);

/// <summary>Everything the compose window holds (saved as JSON in mail.drafts.state).</summary>
// A list sent as null is an empty one (BUG-447).
public sealed record DraftState
{
    public string? From { get; init; }
    public IReadOnlyList<DraftAddress> To { get; init => field = value ?? []; } = [];
    public IReadOnlyList<DraftAddress> Cc { get; init => field = value ?? []; } = [];
    public IReadOnlyList<DraftAddress> Bcc { get; init => field = value ?? []; } = [];
    public string Subject { get; init; } = "";
    public string Html { get; init; } = "";
    public string? InReplyTo { get; init; }
    public IReadOnlyList<string> References { get; init => field = value ?? []; } = [];
    public Guid? ReplyToMessageId { get; init; }
    public string Mode { get; init; } = "new";
    public IReadOnlyList<DraftAttachment> Attachments { get; init => field = value ?? []; } = [];

    /// <summary>Outlook "Share link" from OneDrive: BlueDrive files linked in the text (docs/16 D3), at most 20.</summary>
    public IReadOnlyList<DraftDriveLink> DriveLinks { get; init => field = value ?? []; } = [];

    /// <summary>Confidential mode (Phase 12): outside recipients get a link instead of the message.</summary>
    public DraftConfidential? Confidential { get; init; }

    /// <summary>Outlook's "Importance": "high", "low" or "normal".</summary>
    public string Importance { get; init; } = DraftImportance.Normal;

    /// <summary>Outlook's "Request a read receipt": Disposition-Notification-To the From address (RFC 8098).</summary>
    public bool ReadReceipt { get; init; }

    /// <summary>Outlook's "Request a delivery receipt": a delivery status notification when the message arrives (RFC 3461/3464).</summary>
    public bool DeliveryReceipt { get; init; }

    /// <summary>Outlook's "Direct replies to": Reply-To addresses (RFC 5322 3.6.2), at most 10.</summary>
    public IReadOnlyList<DraftAddress> ReplyTo { get; init; } = [];

    /// <summary>Outlook's "Use voting buttons": the choices recipients answer with (2 to 6), or null.</summary>
    public IReadOnlyList<string>? VotingOptions { get; init; }

    /// <summary>Outlook's "Sensitivity": "normal", "personal", "private" or "confidential" (Sensitivity header).</summary>
    public string Sensitivity { get; init; } = "normal";

    /// <summary>Outlook's "Expires after": the message shows as expired after this time (Expires header), or null.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Outlook "Flag for Recipients": the flag text ("Follow up", "Reply"…) or null, and when it is due.</summary>
    public string? RecipientFlag { get; init; }

    public DateTimeOffset? RecipientFlagDue { get; init; }

    /// <summary>Outlook "Format Text › Plain Text": only a text/plain body is sent (pictures in the text become attachments).</summary>
    public bool PlainText { get; init; }

    /// <summary>Outlook "Save Sent Item To": a label of the mailbox the Sent copy also gets; null = Sent only.</summary>
    public Guid? SaveSentLabelId { get; init; }

    /// <summary>Outlook "Sign" (S/MIME, docs/00 D44); null = the person's setting "add a digital signature to every message".</summary>
    public bool? SmimeSign { get; init; }

    /// <summary>Outlook "Encrypt with S/MIME"; null = the person's setting "encrypt every message".</summary>
    public bool? SmimeEncrypt { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public IEnumerable<DraftAddress> AllRecipients => To.Concat(Cc).Concat(Bcc);
}

public static class DraftImportance
{
    public const string High = "high";
    public const string Normal = "normal";
    public const string Low = "low";

    public static string Normalize(string? value) => value?.ToLowerInvariant() switch { High => High, Low => Low, _ => Normal };

    public static short ToPriority(string? value) => Normalize(value) switch { High => MessagePriority.High, Low => MessagePriority.Low, _ => MessagePriority.Normal };
}

public sealed class ComposeException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// Turns a draft into RFC 5322 bytes with <see cref="MessageBuilder"/> (PROMPT 6.4): multipart/alternative
/// (text from the HTML + HTML), multipart/related for inline images (cid:{upload}@upload in the editor HTML),
/// multipart/mixed for files; RFC 2047/2231 encodings; Message-ID from the configured host name.
/// Files above the link threshold become download links instead of attachments.
/// </summary>
public sealed partial class MimeComposer(UploadStore uploads, PgMailStore store, BlueMailDbContext db, BmSettings settings)
{
    public const long LinkThresholdBytes = 25L * 1024 * 1024;

    /// <summary>
    /// Most a composed message carries inside it (attachments that cannot become links: inline images, forwarded parts and
    /// messages). The message is built in memory, twice when sent: without a bound, 100 attachments of a draft (or one upload
    /// of 2 GB in a draft) ran the API and the outbound process out of memory (BUG-285).
    /// </summary>
    public const long MaxEmbeddedBytes = 50L * 1024 * 1024;
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(30);

    public static MailboxAddress Addr(DraftAddress a) => new(string.IsNullOrWhiteSpace(a.Name) ? null : a.Name.Trim(), a.Address.Trim());

    /// <summary>
    /// Outlook's default message font: the body is wrapped in a block with the sender's chosen font and size, so the reader
    /// sees what the editor showed. Text the user formatted keeps its own font. Nothing is added for the defaults.
    /// </summary>
    public async Task<string> WithDefaultFontAsync(MailboxAccess access, string html, CancellationToken ct)
    {
        if (html.Length == 0)
        {
            return html;
        }

        var json = await db.UserSettings.IgnoreQueryFilters().AsNoTracking().Where(x => x.UserId == access.ActorUserId).Select(x => x.Settings).FirstOrDefaultAsync(ct);
        var s = Me.MailSettings.Parse(json);
        var style = new StringBuilder();
        if (Me.MailSettings.ComposeFontFamilies.TryGetValue(s.ComposeFontFamily, out var family))
        {
            style.Append("font-family:").Append(family).Append(';');
        }

        if (Me.MailSettings.ComposeFontSizes.TryGetValue(s.ComposeFontSize, out var size))
        {
            style.Append("font-size:").Append(size).Append(';');
        }

        return style.Length == 0 ? html : $"<div style=\"{style}\">{html}</div>";
    }

    /// <summary>
    /// At most how many bytes of files a message built from the draft carries, from the stored files: the sizes in the draft are
    /// the client's, and a draft that said 0 got through the memory budget of the sending process with 50 MB (BUG-287).
    /// </summary>
    public async Task<long> EmbeddedBytesAsync(MailboxAccess access, DraftState s, CancellationToken ct)
    {
        long total = 0;
        var counted = new HashSet<(Guid, string?)>();
        foreach (var a in s.Attachments)
        {
            // The pictures and files of one message together are no larger than it is.
            if (a is { Kind: "part", MessageId: { } source })
            {
                var again = !counted.Add((source, a.PartPath));
                if (!counted.Add((source, null)) && !again)
                {
                    continue;
                }
            }

            total += a switch
            {
                { Kind: "upload", UploadId: { } u } => await db.Uploads.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.Id == u && x.TenantId == access.TenantId && x.UserId == access.ActorUserId).Select(x => (long?)x.Length).FirstOrDefaultAsync(ct) ?? 0,
                { Kind: "part", MessageId: { } m } => await db.Messages.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.Id == m && x.TenantId == access.TenantId).Select(x => (long?)x.Size).FirstOrDefaultAsync(ct) ?? 0,
                { Kind: "message", MessageId: { } m } => await db.Messages.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.Id == m && x.TenantId == access.TenantId).Select(x => (long?)x.Size).FirstOrDefaultAsync(ct) ?? 0,
                _ => 0,
            };
            if (total >= MaxEmbeddedBytes)
            {
                return MaxEmbeddedBytes; // more is refused or goes as links
            }
        }

        return total;
    }

    /// <summary>
    /// The files a draft takes from other messages (forwarded files), each message read once: once per file read the whole
    /// message again, and a draft of 100 small files of one 50 MB message read 5 GB at every save (BUG-322).
    /// </summary>
    private async Task<Dictionary<(Guid Message, string Part), (AttachmentInfo Info, byte[] Content)>> PartsOfOtherMessagesAsync(MailboxAccess access,
        DraftState s, CancellationToken ct)
    {
        var found = new Dictionary<(Guid, string), (AttachmentInfo, byte[])>();
        long total = 0;
        foreach (var group in s.Attachments.Where(a => a is { Kind: "part", MessageId: not null, PartPath: not null }).GroupBy(a => a.MessageId!.Value))
        {
            var source = group.Key;
            await store.ForEachPartAsync(access, source, [.. group.Select(a => a.PartPath!).Distinct(StringComparer.Ordinal)], async (info, content, t) =>
            {
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy, t);
                total += copy.Length;
                if (total > MaxEmbeddedBytes)
                {
                    throw new ComposeException("message_too_large");
                }

                found[(source, info.PartPath)] = (info, copy.ToArray());
            }, ct);
        }

        return found;
    }

    public async Task<byte[]> BuildAsync(MailboxAccess access, DraftState s, string messageId, DateTimeOffset date, bool includeBcc, bool makeLinks,
        CancellationToken ct)
    {
        s = s with { Attachments = [.. s.Attachments.Where(a => a.GoesWith(s.Html))] };
        var html = s.Html;
        var atts = new List<BuilderAttachment>();
        var links = new List<(string Name, long Size, string? Url)>();
        long embedded = 0;
        var fromMessages = await PartsOfOtherMessagesAsync(access, s, ct);
        foreach (var a in s.Attachments)
        {
            byte[]? content = null;
            long? declared = null;
            if (a.Kind == "upload" && a.UploadId is { } uid)
            {
                var up = await db.Uploads.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == uid && u.TenantId == access.TenantId && u.UserId == access.ActorUserId && u.DeletedAt == null, ct)
                    ?? throw new ComposeException("attachment_missing");
                if (up.Offset != up.Length || up.ScanStatus is null)
                {
                    throw new ComposeException("upload_incomplete"); // not scanned yet is not finished (BUG-318)
                }

                if (up.ScanStatus == nameof(VirusStatus.Infected))
                {
                    throw new ComposeException("attachment_infected");
                }

                // Files go as links once the message would pass the link size with them (as Gmail does). A draft keeps such a file
                // in its state only: the copy in Drafts names it (no link is made before the message is sent).
                if (!a.Inline && (up.Length > LinkThresholdBytes || embedded + up.Length > LinkThresholdBytes))
                {
                    links.Add((a.FileName, up.Length, makeLinks ? await CreateLinkAsync(access, up, ct) : null));
                    continue;
                }

                if (embedded + up.Length > MaxEmbeddedBytes)
                {
                    throw new ComposeException("message_too_large");
                }

                declared = up.Length;
                content = await uploads.ReadAllAsync(access.TenantId, uid, up.Chunks, ct);
            }
            else if (a.Kind == "part" && a.MessageId is { } mid && a.PartPath is { } path)
            {
                if (!fromMessages.TryGetValue((mid, path), out var part))
                {
                    if (a.Inline)
                    {
                        continue; // the message quoted was deleted since: its text is answered all the same
                    }

                    throw new ComposeException("attachment_missing");
                }

                if (part.Info.VirusStatus == VirusStatus.Infected)
                {
                    throw new ComposeException("attachment_infected");
                }

                content = part.Content;
            }
            else if (a.Kind == "message" && a.MessageId is { } fwd)
            {
                // Forward as attachment: the whole original, as received (message/rfc822).
                using var raw = new MemoryStream();
                if (!await store.CopyRawAsync(access, fwd, raw, ct))
                {
                    throw new ComposeException("attachment_missing");
                }

                content = raw.ToArray();
            }

            if (content is null)
            {
                continue;
            }

            embedded += Math.Max(declared ?? 0, content.LongLength);
            if (embedded > MaxEmbeddedBytes)
            {
                throw new ComposeException("message_too_large");
            }

            var bytes = content;
            atts.Add(new BuilderAttachment
            {
                FileName = a.FileName,
                ContentType = a.ContentType,
                Open = () => new MemoryStream(bytes, writable: false),
                ContentId = s.PlainText ? null : a.PictureId,
            });
        }

        if (links.Count > 0)
        {
            var sb = new StringBuilder(html).Append("<div style=\"margin-top:16px\">");
            foreach (var (name, size, url) in links)
            {
                var mb = Math.Round(size / 1048576.0, 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (url is null)
                {
                    sb.Append("<p>📎 ").Append(System.Net.WebUtility.HtmlEncode(name)).Append(" (").Append(mb).Append(" MB)</p>");
                    continue;
                }

                sb.Append("<p>📎 <a href=\"").Append(System.Net.WebUtility.HtmlEncode(url)).Append("\">").Append(System.Net.WebUtility.HtmlEncode(name))
                  .Append("</a> (").Append(mb).Append(" MB)</p>");
            }

            html = sb.Append("</div>").ToString();
        }

        html = await WithDefaultFontAsync(access, html, ct);

        // The editor shows inline images from blob: URLs; the stored HTML references them as cid:{upload}@upload.
        var text = HtmlToText.Convert(html);
        // MessageBuilder writes MIME-Version itself (a second one here made every composed message carry two, BUG-088).
        List<(string Name, string Value)> headers = [.. MessagePriority.Headers(DraftImportance.ToPriority(s.Importance))];
        if (s.ReadReceipt && s.From is { Length: > 0 } dnt)
        {
            headers.Add(("Disposition-Notification-To", "<" + dnt.Trim() + ">"));
        }

        if (Voting.Format(s.VotingOptions) is { } voting)
        {
            headers.Add((Voting.Header, voting));
        }

        if (MessageSensitivity.Header(s.Sensitivity) is { } sensitivity)
        {
            headers.Add(("Sensitivity", sensitivity));
        }

        if (s.ExpiresAt is { } expires)
        {
            headers.Add(("Expires", DateParser.Format(expires)));
        }

        if (MessageFacts.FlagRequestText(s.RecipientFlag) is { } flag)
        {
            headers.Add(("X-Message-Flag", flag));
            if (s.RecipientFlagDue is { } due)
            {
                headers.Add(("Reply-By", DateParser.Format(due)));
            }
        }

        var builder = new MessageBuilder
        {
            From = Addr(new DraftAddress(null, s.From ?? "")) with { Name = await DisplayNameAsync(access, s.From, ct) },
            Sender = await OnBehalfSenderAsync(access, s.From, ct),
            To = s.To.Select(Addr).ToList(),
            Cc = s.Cc.Select(Addr).ToList(),
            Bcc = s.Bcc.Select(Addr).ToList(),
            ReplyTo = (s.ReplyTo ?? []).Select(Addr).ToList(),
            IncludeBccHeader = includeBcc,
            Subject = s.Subject,
            Date = date,
            MessageId = messageId,
            InReplyTo = s.InReplyTo,
            References = s.References,
            TextBody = text,
            HtmlBody = s.PlainText || html.Length == 0 ? null : html,
            Attachments = atts,
            ExtraHeaders = headers,
        };
        return builder.ToBytes();
    }

    /// <summary>The user as Sender when From is a shared mailbox they may only send on behalf of; null otherwise.</summary>
    private async Task<MailboxAddress?> OnBehalfSenderAsync(MailboxAccess access, string? from, CancellationToken ct)
    {
        if (from is null)
        {
            return null;
        }

        var address = from.ToLowerInvariant();
        var onBehalf = await (from m in db.SharedMailboxMembers.IgnoreQueryFilters()
                              join sm in db.SharedMailboxes.IgnoreQueryFilters() on m.SharedMailboxId equals sm.Id
                              where m.TenantId == access.TenantId && m.UserId == access.ActorUserId && sm.Email == address
                                    && m.CanSendOnBehalf && !m.CanSendAs && m.DeletedAt == null && sm.DeletedAt == null
                                    && !db.Mailboxes.IgnoreQueryFilters().Any(b => b.TenantId == access.TenantId && b.OwnerId == sm.Id && b.OwnerKind == MailboxOwnerKind.Shared && b.LockedAt != null && b.DeletedAt == null) // BUG-385
                              select sm.Id).AnyAsync(ct)
                       || await SenderPolicy.Delegated(db, access).AnyAsync(d => d.Email == address && d.CanSendOnBehalf && !d.CanSendAs, ct);
        if (!onBehalf)
        {
            return null;
        }

        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == access.ActorUserId).Select(u => new { u.DisplayName, u.PrimaryEmail }).FirstAsync(ct);
        return new MailboxAddress(user.DisplayName, user.PrimaryEmail);
    }

    private async Task<string?> DisplayNameAsync(MailboxAccess access, string? from, CancellationToken ct)
    {
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == access.ActorUserId).Select(u => new { u.DisplayName, u.PrimaryEmail }).FirstAsync(ct);
        if (from is not null && !from.Equals(user.PrimaryEmail, StringComparison.OrdinalIgnoreCase))
        {
            var shared = await db.SharedMailboxes.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == access.TenantId && m.Email == from.ToLowerInvariant()).Select(m => m.Name).FirstOrDefaultAsync(ct);
            shared ??= await SenderPolicy.Delegated(db, access).Where(d => d.Email == from.ToLowerInvariant()).Select(d => d.Name).FirstOrDefaultAsync(ct);
            if (shared is not null)
            {
                return shared;
            }
        }

        return user.DisplayName;
    }

    private async Task<string> CreateLinkAsync(MailboxAccess access, Upload up, CancellationToken ct)
    {
        var token = Base64UrlToken();
        db.LargeAttachments.Add(new LargeAttachment
        {
            TenantId = access.TenantId,
            UserId = access.ActorUserId,
            ObjectKey = UploadStore.ChunkKey(access.TenantId, up.Id, 0)[..^7],
            FileName = up.FileName,
            ContentType = up.ContentType,
            Size = up.Length,
            TokenHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token))),
            ExpiresAt = DateTimeOffset.UtcNow.Add(LinkLifetime),
        });
        // The upload must outlive the link.
        await db.Uploads.IgnoreQueryFilters().Where(u => u.Id == up.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.Add(LinkLifetime).AddDays(1)), ct);
        await db.SaveChangesAsync(ct);
        return settings.WebUrl + "/api/v1/files/" + token;
    }

    private static string Base64UrlToken() => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));

}

/// <summary>
/// Drafts (PROMPT 6.4): the compose state is kept in mail.drafts and every save stores a fresh RFC 5322 version
/// in the Drafts label (the previous version is expunged), so the draft is a real message for IMAP clients.
/// </summary>
public sealed class DraftService(BlueMailDbContext db, PgMailStore store, MimeComposer composer, SenderPolicy senders, BmSettings settings)
{
    /// <param name="SendError">Why its last send failed for good (BUG-112), in the reader's language; null when it did not.</param>
    public sealed record DraftDto(Guid Id, int Version, DraftState State, Guid? MessageId, DateTimeOffset UpdatedAt, string? SendError = null);

    public async Task<DraftDto> SaveAsync(MailboxAccess access, Guid? draftId, int? expectedVersion, DraftState state, CancellationToken ct)
    {
        access.Require(MailboxRights.Write);
        state = state with { From = state.From ?? await senders.DefaultFromAsync(access, ct), Importance = DraftImportance.Normalize(state.Importance),
            // Only a label of this mailbox the user made (not a system one).
            SaveSentLabelId = state.SaveSentLabelId is { } sl && await db.Labels.IgnoreQueryFilters().AnyAsync(l => l.Id == sl && l.MailboxId == access.MailboxId
                && l.TenantId == access.TenantId && l.SystemKey == null && l.DeletedAt == null, ct) ? sl : null,
            VotingOptions = Voting.Normalize(state.VotingOptions), Sensitivity = MessageSensitivity.Parse(state.Sensitivity) ?? "normal",
            // An expiry in the past or more than ten years ahead is dropped.
            ExpiresAt = state.ExpiresAt is { } x && x > DateTimeOffset.UtcNow && x < DateTimeOffset.UtcNow.AddYears(10) ? x.ToUniversalTime() : null,
            DriveLinks = Mail.DriveSharing.Normalize(state.DriveLinks, state.Html) };
        Draft draft;
        if (draftId is { } id)
        {
            draft = await db.Drafts.IgnoreQueryFilters()
                .FirstOrDefaultAsync(d => d.Id == id && d.TenantId == access.TenantId && d.MailboxId == access.MailboxId && d.UserId == access.ActorUserId && d.DeletedAt == null, ct)
                ?? throw new ComposeException("draft_not_found");
            if (expectedVersion is { } v && v != draft.Version)
            {
                throw new ComposeException("draft_changed");
            }

            if (await db.Outgoing.IgnoreQueryFilters().AnyAsync(o => o.DraftId == id && (o.Status == OutgoingStatus.UndoWindow || o.Status == OutgoingStatus.Scheduled || o.Status == OutgoingStatus.Submitting), ct))
            {
                throw new ComposeException("draft_sending");
            }
        }
        else
        {
            draft = new Draft { TenantId = access.TenantId, MailboxId = access.MailboxId, UserId = access.ActorUserId };
            db.Drafts.Add(draft);
        }

        // Every save builds the message with its files (up to 50 MB): saves of many people at once wait within the API's budget.
        using var memory = await Scanning.MessageMemory.ReserveAsync((state.Html.Length * 2L + await composer.EmbeddedBytesAsync(access, state, ct) * 4 / 3) * 2, ct);
        var bytes = await composer.BuildAsync(access, state, MessageBuilder.NewMessageId(settings.MailHostname), DateTimeOffset.UtcNow, includeBcc: true, makeLinks: false, ct);
        // A new draft is a new message: it does not go past the quota (BUG-220). Saving one already there stays possible.
        if (db.Entry(draft).State == EntityState.Added)
        {
            if (await store.WouldExceedQuotaAsync(access, bytes.Length, ct))
            {
                throw new ComposeException("mailbox_full");
            }
        }

        var stream = new MemoryStream(bytes, writable: false);
        var facts = MessageFacts.Extract(MimeMessage.Parse(stream), stream);
        stream.Position = 0;
        var delivered = await store.DeliverAsync(new DeliveryRequest(access.TenantId, stream, facts,
            [new MailboxDelivery(access.MailboxId, [SystemLabels.Drafts], Seen: true, Draft: true)], DateTimeOffset.UtcNow), ct);

        var old = draft.MessageId;
        draft.MessageId = delivered[0].MessageId;
        draft.State = JsonSerializer.Serialize(state, DraftState.Json);
        draft.Version++;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await store.ApplyAsync(access, [delivered[0].MessageId], new MessageChange { Expunge = true }, ct);
            throw new ComposeException("draft_changed");
        }

        if (old is { } o)
        {
            await store.ApplyAsync(access, [o], new MessageChange { Expunge = true }, ct);
        }

        return new DraftDto(draft.Id, draft.Version, state, draft.MessageId, draft.UpdatedAt);
    }

    public async Task<DraftDto?> GetAsync(MailboxAccess access, Guid draftId, CancellationToken ct)
    {
        var d = await db.Drafts.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == draftId && x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.UserId == access.ActorUserId && x.DeletedAt == null, ct);
        return d is null ? null : new DraftDto(d.Id, d.Version, JsonSerializer.Deserialize<DraftState>(d.State, DraftState.Json)!, d.MessageId, d.UpdatedAt);
    }

    /// <summary>The draft whose current version is this message (opening a draft from the Drafts list).</summary>
    public async Task<Guid?> FindByMessageAsync(MailboxAccess access, Guid messageId, CancellationToken ct) =>
        await db.Drafts.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.MessageId == messageId && x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.DeletedAt == null)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);

    public async Task DiscardAsync(MailboxAccess access, Guid draftId, CancellationToken ct)
    {
        // Before anything changes: the store's own check came after the draft was marked deleted (BUG-168).
        access.Require(MailboxRights.Write);
        var d = await db.Drafts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.Id == draftId && x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.UserId == access.ActorUserId && x.DeletedAt == null, ct)
            ?? throw new ComposeException("draft_not_found");
        if (await db.Outgoing.IgnoreQueryFilters().AnyAsync(o => o.DraftId == draftId && (o.Status == OutgoingStatus.UndoWindow || o.Status == OutgoingStatus.Scheduled || o.Status == OutgoingStatus.Submitting), ct))
        {
            throw new ComposeException("draft_sending");
        }

        d.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        if (d.MessageId is { } m)
        {
            await store.ApplyAsync(access, [m], new MessageChange { Expunge = true }, ct);
        }
    }
}

/// <summary>Which From addresses a user may use (PROMPT 2.2 step 2): own address, aliases, shared mailboxes with send-as.</summary>
public sealed class SenderPolicy(BlueMailDbContext db)
{
    public sealed record FromOption(string Address, string Name, string Kind);

    /// <summary>Set by name: a query goes on filtering it in SQL, which it cannot after a constructor.</summary>
    public sealed class DelegatedAddress
    {
        public required string Email { get; init; }
        public required string Name { get; init; }
        public bool CanSendAs { get; init; }
        public bool CanSendOnBehalf { get; init; }
    }

    /// <summary>Colleagues whose mailbox the caller was given rights to (P-MAIL-19), while it is in use; only their main address.</summary>
    public static IQueryable<DelegatedAddress> Delegated(BlueMailDbContext db, MailboxAccess access) =>
        from d in db.MailboxDelegates.IgnoreQueryFilters()
        join u in db.Users.IgnoreQueryFilters() on d.OwnerUserId equals u.Id
        where d.TenantId == access.TenantId && d.UserId == access.ActorUserId && d.DeletedAt == null && u.DeletedAt == null
              && db.Mailboxes.IgnoreQueryFilters().Any(b => b.TenantId == access.TenantId && b.OwnerId == u.Id && b.OwnerKind == MailboxOwnerKind.User && b.LockedAt == null && b.DeletedAt == null)
        select new DelegatedAddress { Email = u.PrimaryEmail, Name = u.DisplayName, CanSendAs = d.CanSendAs, CanSendOnBehalf = d.CanSendOnBehalf };

    public async Task<IReadOnlyList<FromOption>> OptionsAsync(MailboxAccess access, CancellationToken ct)
    {
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == access.ActorUserId && u.TenantId == access.TenantId)
            .Select(u => new { u.PrimaryEmail, u.DisplayName }).FirstAsync(ct);
        var list = new List<FromOption> { new(user.PrimaryEmail, user.DisplayName, "primary") };
        list.AddRange(await db.UserAliases.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.TenantId == access.TenantId && a.UserId == access.ActorUserId && a.DeletedAt == null)
            .OrderBy(a => a.Email).Select(a => new FromOption(a.Email, user.DisplayName, "alias")).ToListAsync(ct));
        list.AddRange(await (from m in db.SharedMailboxMembers.IgnoreQueryFilters()
                             join s in db.SharedMailboxes.IgnoreQueryFilters() on m.SharedMailboxId equals s.Id
                             where m.TenantId == access.TenantId && m.UserId == access.ActorUserId && m.CanSendAs && m.DeletedAt == null && s.DeletedAt == null
                                   // A shared mailbox whose resource BlueID turned off (locked) is not a From (BUG-385).
                                   && !db.Mailboxes.IgnoreQueryFilters().Any(b => b.TenantId == access.TenantId && b.OwnerId == s.Id && b.OwnerKind == MailboxOwnerKind.Shared && b.LockedAt != null && b.DeletedAt == null)
                             orderby s.Email
                             select new FromOption(s.Email, s.Name, "shared")).AsNoTracking().ToListAsync(ct));
        // "Send on behalf" (PROMPT 7.3): From is the shared mailbox, Sender is the user (RFC 5322 3.6.2).
        list.AddRange(await (from m in db.SharedMailboxMembers.IgnoreQueryFilters()
                             join s in db.SharedMailboxes.IgnoreQueryFilters() on m.SharedMailboxId equals s.Id
                             where m.TenantId == access.TenantId && m.UserId == access.ActorUserId && m.CanSendOnBehalf && !m.CanSendAs
                                   && m.DeletedAt == null && s.DeletedAt == null
                                   && !db.Mailboxes.IgnoreQueryFilters().Any(b => b.TenantId == access.TenantId && b.OwnerId == s.Id && b.OwnerKind == MailboxOwnerKind.Shared && b.LockedAt != null && b.DeletedAt == null)
                             orderby s.Email
                             select new FromOption(s.Email, s.Name, "onBehalf")).AsNoTracking().ToListAsync(ct));
        // The same rights on a colleague's mailbox: From is the colleague.
        list.AddRange((await Delegated(db, access).AsNoTracking().ToListAsync(ct)).Where(d => d.CanSendAs || d.CanSendOnBehalf).OrderBy(d => d.Email, StringComparer.Ordinal)
            .Select(d => new FromOption(d.Email, d.Name, d.CanSendAs ? "shared" : "onBehalf")));
        // The first one is the default. In an open shared mailbox that is its address, as in Outlook: new mail, and answers to mail that
        // came through a group, left from there in the person's own name (BUG-680).
        var open = await (from b in db.Mailboxes.IgnoreQueryFilters()
                          join s in db.SharedMailboxes.IgnoreQueryFilters() on b.OwnerId equals s.Id
                          where b.TenantId == access.TenantId && b.Id == access.MailboxId && b.OwnerKind == MailboxOwnerKind.Shared
                          select s.Email).FirstOrDefaultAsync(ct);
        if (access.Delegated)
        {
            open = await db.Users.IgnoreQueryFilters().Where(u => u.Id == access.PersonId).Select(u => u.PrimaryEmail).FirstOrDefaultAsync(ct);
        }

        return open is null ? list : [.. list.OrderBy(o => o.Address.Equals(open, StringComparison.OrdinalIgnoreCase) ? 0 : 1)];
    }

    public async Task<string> DefaultFromAsync(MailboxAccess access, CancellationToken ct) => (await OptionsAsync(access, ct))[0].Address;

    public async Task<bool> MayUseAsync(MailboxAccess access, string from, CancellationToken ct) =>
        (await OptionsAsync(access, ct)).Any(o => o.Address.Equals(from, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Send requests (PROMPT 6.4): sending a draft creates one outgoing row in UNDO_WINDOW (or SCHEDULED); undo and
/// cancel are conditional updates. The unique index ux_outgoing_draft_pending makes "send twice" impossible even
/// with two windows or two clicks.
/// </summary>
public sealed class SendService(BlueMailDbContext db, PgMailStore store, SenderPolicy senders, DraftService drafts, BmSettings settings,
    SecureMail.SmimeSending smime, TenantSendingLimit sendingLimit, Admin.Policies.PolicyService policies, Admin.Directory.GroupPosting groups)
{
    public const int MaxRecipients = 500;
    public static readonly int[] UndoChoices = [5, 10, 20, 30];

    public sealed record SendResult(Guid OutgoingId, Guid DraftId, DateTimeOffset SendAt, bool Scheduled)
    {
        /// <summary>What BlueDrive did for each recipient of each linked file (docs/16 D3); empty without links.</summary>
        public IReadOnlyList<Mail.DriveShareResult> DriveShares { get; init; } = [];
    }

    public async Task<SendResult> SendAsync(MailboxAccess access, Guid draftId, DateTimeOffset? scheduleAt, bool archive, int undoSeconds, CancellationToken ct)
    {
        access.Require(MailboxRights.Write);
        var draft = await drafts.GetAsync(access, draftId, ct) ?? throw new ComposeException("draft_not_found");
        var s = draft.State;
        var recipients = s.AllRecipients.ToList();
        if (recipients.Count == 0)
        {
            throw new ComposeException("no_recipients");
        }

        if (recipients.Count > MaxRecipients)
        {
            throw new ComposeException("too_many_recipients");
        }

        if (recipients.FirstOrDefault(r => !EmailAddress.TryParse(r.Address, out _)) is { } bad)
        {
            throw new ComposeException("invalid_recipient:" + bad.Address);
        }

        // Reply-To is checked like a recipient: a broken one would only show up when someone answers.
        if ((s.ReplyTo ?? []).FirstOrDefault(r => !EmailAddress.TryParse(r.Address, out _)) is { } badReplyTo)
        {
            throw new ComposeException("invalid_recipient:" + badReplyTo.Address);
        }

        if (s.From is null || !await senders.MayUseAsync(access, s.From, ct))
        {
            throw new ComposeException("from_not_allowed");
        }

        // The names the message will carry, whatever their source: an upload checked under another name, a renamed one, or a
        // part of another message (BUG-193). The policy as it is now, not when the file was uploaded.
        var blocked = await policies.ListAsync(access.TenantId, await policies.OrgUnitOfAsync(access.ActorUserId, ct), Admin.Policies.PolicyKeys.BlockedExtensions, ct);
        if (s.Attachments.Any(a => a.Kind != "message" && Admin.Policies.PolicyService.ExtensionBlocked(blocked, a.FileName)))
        {
            throw new ComposeException("attachment_type_blocked");
        }

        // The files inside an attached message count too, as at the MX and the submission port (BUG-211).
        if (blocked.Count > 0)
        {
            // Files taken from other messages: each message read once, and only its attached messages looked into (BUG-322).
            foreach (var group in s.Attachments.Where(a => a is { Kind: "part", MessageId: not null, PartPath: not null }).GroupBy(a => a.MessageId!.Value))
            {
                await store.ForEachPartAsync(access, group.Key, [.. group.Select(a => a.PartPath!).Distinct(StringComparer.Ordinal)], async (info, content, t) =>
                {
                    if (!info.ContentType.Equals("message/rfc822", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    await using var inner = BlobStore.TempFile();
                    await content.CopyToAsync(inner, t);
                    inner.Position = 0;
                    if (MimeMessage.Parse(inner).Root.Walk().Any(p => p.FileName is { } name && Admin.Policies.PolicyService.ExtensionBlocked(blocked, name)))
                    {
                        throw new ComposeException("attachment_type_blocked");
                    }
                }, ct);
            }

            foreach (var a in s.Attachments)
            {
                // Read from temporary files: up to 100 attached messages of 50 MB each were read whole into the API's memory, and
                // every attached part decoded whole only to see whether it is a message (BUG-291).
                Stream? inner = null;
                try
                {
                    if (a.Kind == "message" && a.MessageId is { } fwd)
                    {
                        inner = BlobStore.TempFile();
                        if (!await store.CopyRawAsync(access, fwd, inner, ct))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        continue;
                    }

                    inner.Position = 0;
                    if (MimeMessage.Parse(inner).Root.Walk().Any(p => p.FileName is { } name && Admin.Policies.PolicyService.ExtensionBlocked(blocked, name)))
                    {
                        throw new ComposeException("attachment_type_blocked");
                    }
                }
                finally
                {
                    if (inner is not null)
                    {
                        await inner.DisposeAsync();
                    }
                }
            }
        }

        // S/MIME problems (no certificate, a recipient without one) are told now, not after the undo window.
        await smime.PlanAsync(access, s, ct);

        // A full mailbox does not send (PROMPT 2.5: the quota is checked when sending; the Sent copy would go past it, BUG-220).
        if (await store.WouldExceedQuotaAsync(access, 0, ct))
        {
            throw new ComposeException("mailbox_full");
        }

        // The organisation's daily sending limit (BUG-122: set by the platform, never applied). Counted when the send is accepted.
        var outsideMembers = await groups.CountOutsideMembersAsync(recipients.Select(r => r.Address), ct);
        if (await sendingLimit.ReserveAsync(access.TenantId, access.ActorUserId, recipients.Count + outsideMembers, 0, ct) is { } limited)
        {
            throw new ComposeException(limited);
        }

        var now = DateTimeOffset.UtcNow;
        var scheduled = scheduleAt is { } at && at > now.AddSeconds(30);
        var sendAt = scheduled ? scheduleAt!.Value.ToUniversalTime() : now.AddSeconds(UndoChoices.Contains(undoSeconds) ? undoSeconds : 5);
        var outgoing = new Outgoing
        {
            TenantId = access.TenantId,
            UserId = access.ActorUserId,
            MailboxId = access.MailboxId,
            DraftId = draftId,
            FromAddress = s.From,
            Status = scheduled ? OutgoingStatus.Scheduled : OutgoingStatus.UndoWindow,
            SendAt = sendAt,
            RfcMessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            ArchiveThread = archive,
        };
        db.Outgoing.Add(outgoing);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            await sendingLimit.ReleaseAsync(access.TenantId, access.ActorUserId, recipients.Count + outsideMembers); // a second click counted twice
            throw new ComposeException("already_sending");
        }

        if (scheduled && draft.MessageId is { } m)
        {
            await store.ApplyAsync(access, [m], new MessageChange { AddSystem = [SystemLabels.Scheduled], RemoveSystem = [SystemLabels.Drafts] }, ct);
        }

        return new SendResult(outgoing.Id, draftId, sendAt, scheduled);
    }

    /// <summary>Undo (during the undo window) or cancel a scheduled send. False when it is already being sent.</summary>
    public async Task<Guid?> CancelAsync(MailboxAccess access, Guid outgoingId, CancellationToken ct)
    {
        access.Require(MailboxRights.Write);
        var row = await db.Outgoing.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == outgoingId && o.TenantId == access.TenantId && o.UserId == access.ActorUserId, ct);
        if (row is null)
        {
            return null;
        }

        var draft = await drafts.GetAsync(access, row.DraftId, ct); // as it was sent: it cannot change before the next line
        var n = await db.Outgoing.IgnoreQueryFilters()
            .Where(o => o.Id == outgoingId && (o.Status == OutgoingStatus.UndoWindow || o.Status == OutgoingStatus.Scheduled))
            .ExecuteUpdateAsync(o => o.SetProperty(x => x.Status, OutgoingStatus.Cancelled).SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
        if (n == 0)
        {
            return null;
        }

        // Not sent: its recipients do not count for today. A mail scheduled on an earlier day was counted then.
        if (draft is not null && row.CreatedAt.UtcDateTime.Date == DateTime.UtcNow.Date)
        {
            var recipients = draft.State.AllRecipients.ToList();
            await sendingLimit.ReleaseAsync(access.TenantId, access.ActorUserId, recipients.Count + await groups.CountOutsideMembersAsync(recipients.Select(r => r.Address), ct));
        }

        if (row.Status == OutgoingStatus.Scheduled && draft is { MessageId: { } m })
        {
            await store.ApplyAsync(access, [m], new MessageChange { AddSystem = [SystemLabels.Drafts], RemoveSystem = [SystemLabels.Scheduled] }, ct);
        }

        return row.DraftId;
    }

    public async Task<IReadOnlyList<Outgoing>> PendingAsync(MailboxAccess access, CancellationToken ct) =>
        await db.Outgoing.IgnoreQueryFilters().AsNoTracking()
            .Where(o => o.TenantId == access.TenantId && o.UserId == access.ActorUserId &&
                        (o.Status == OutgoingStatus.UndoWindow || o.Status == OutgoingStatus.Scheduled || o.Status == OutgoingStatus.Submitting))
            .OrderBy(o => o.SendAt).ToListAsync(ct);
}
