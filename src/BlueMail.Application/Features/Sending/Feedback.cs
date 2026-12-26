using System.Security.Cryptography;
using System.Text;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Sending;

/// <summary>
/// Variable envelope return path (PROMPT 2.4): mail to other servers leaves with MAIL FROM
/// <c>bounces+&lt;message&gt;.&lt;mac&gt;@&lt;sender domain&gt;</c>, so a bounce that arrives days later names the queued
/// message it belongs to. The MAC (HMAC-SHA-256 with a key derived from the master key) stops forged addresses; the
/// domain stays the sender's, so SPF remains aligned for DMARC. Since BUG-185 the address also carries a tag of the
/// recipient domain it went to (<c>bounces+&lt;message&gt;.&lt;mac&gt;.&lt;tag&gt;@…</c>): every recipient sees the return
/// path, and a report to it counts only for that domain's recipients, so one recipient cannot report the others.
/// </summary>
public sealed record VerpTarget(Guid MessageId, string? DomainTag);

public sealed class Verp
{
    public const string Prefix = "bounces+";
    private readonly byte[] _key;

    public Verp(BmSettings settings) : this(Convert.FromBase64String(settings.MasterKeyBase64))
    {
    }

    public Verp(byte[] masterKey) => _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, info: Encoding.ASCII.GetBytes("bluemail-verp-v1"));

    public static bool IsVerp(string address) => address.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The return path of a queued message for its recipients in <paramref name="recipientDomain"/> (62 characters before the @).</summary>
    public string Encode(Guid outboundMessageId, string domain, string recipientDomain) =>
        $"{Prefix}{outboundMessageId:N}.{Mac(outboundMessageId)}.{DomainTag(outboundMessageId, recipientDomain)}@{domain.ToLowerInvariant()}";

    /// <summary>The queued message a return path names, or null when it is not one of ours.</summary>
    public Guid? Decode(string address) => DecodeTarget(address)?.MessageId;

    /// <summary>
    /// The queued message and recipient-domain tag a return path names, or null when it is not one of ours. Addresses made
    /// before BUG-185 have no tag (null).
    /// </summary>
    public VerpTarget? DecodeTarget(string address)
    {
        var at = address.LastIndexOf('@');
        if (at < 0 || !IsVerp(address))
        {
            return null;
        }

        var parts = address[Prefix.Length..at].ToLowerInvariant().Split('.');
        if (parts.Length is not (2 or 3) || !Guid.TryParseExact(parts[0], "N", out var id)
            || (parts.Length == 3 && (parts[2].Length != 8 || !parts[2].All(char.IsAsciiHexDigitLower))))
        {
            return null;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(parts[1]), Encoding.ASCII.GetBytes(Mac(id)))
            ? new VerpTarget(id, parts.Length == 3 ? parts[2] : null)
            : null;
    }

    /// <summary>True when <paramref name="tag"/> is the tag of <paramref name="recipientDomain"/> for this message.</summary>
    public bool TagMatches(Guid outboundMessageId, string recipientDomain, string tag) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(DomainTag(outboundMessageId, recipientDomain)), Encoding.ASCII.GetBytes(tag));

    private string Mac(Guid id) => Convert.ToHexStringLower(HMACSHA256.HashData(_key, id.ToByteArray()))[..12];

    private string DomainTag(Guid id, string recipientDomain) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_key, (byte[])[.. id.ToByteArray(), 0, .. Encoding.UTF8.GetBytes(recipientDomain.Trim().ToLowerInvariant())]))[..8];

    /// <summary>The domain of an address (after the last @), lower case.</summary>
    public static string DomainOf(string address) => address[(address.LastIndexOf('@') + 1)..].ToLowerInvariant();
}

public enum ReportKind { None, DeliveryStatus, Feedback }

public sealed record ReportRecipient(string Address, string Action, string Status, string? Diagnostic);

/// <summary>What a multipart/report says (RFC 6522): a DSN (RFC 3464) or an abuse report (ARF, RFC 5965).</summary>
public sealed record ParsedReport(ReportKind Kind, IReadOnlyList<ReportRecipient> Recipients, string? FeedbackType, string? OriginalMessageId,
    string? OriginalRcpt, string? OriginalMailFrom, string? ReportingMta)
{
    public static readonly ParsedReport None = new(ReportKind.None, [], null, null, null, null, null);
}

public static class ReportParser
{
    public static ParsedReport Parse(byte[] raw)
    {
        MimeMessage msg;
        try
        {
            msg = MimeMessage.Parse(raw);
        }
        catch (InvalidDataException)
        {
            return ParsedReport.None;
        }

        var source = new MemoryStream(raw, writable: false);
        var parts = msg.Root.Walk().ToList();
        var status = parts.FirstOrDefault(p => p.MediaType is "message/delivery-status" or "message/global-delivery-status");
        var feedback = parts.FirstOrDefault(p => p.MediaType == "message/feedback-report");
        string? originalId = null, originalFrom = null;
        var original = parts.FirstOrDefault(p => p.MediaType is "message/rfc822" or "message/global" or "text/rfc822-headers" or "message/rfc822-headers");
        if (original is not null)
        {
            var headers = original.IsMessage ? original.Children[0].Headers : ParseHeaderBlock(original.ReadText(source));
            originalId = MessageIds.ParseSingle(headers.Text("Message-ID"));
            originalFrom = headers.Text("Return-Path")?.Trim().Trim('<', '>');
        }

        if (feedback is not null)
        {
            var groups = Groups(feedback.ReadText(source));
            var f = groups.FirstOrDefault() ?? [];
            var rcpt = Value(f, "Original-Rcpt-To") ?? StripType(Value(f, "Removal-Recipient"));
            return new ParsedReport(ReportKind.Feedback, [], Value(f, "Feedback-Type")?.ToLowerInvariant(), originalId, rcpt?.Trim('<', '>'),
                Value(f, "Original-Mail-From")?.Trim('<', '>') ?? originalFrom, Value(f, "Reporting-MTA") ?? Value(f, "Source"));
        }

        if (status is not null)
        {
            var groups = Groups(status.ReadText(source));
            var rcpts = new List<ReportRecipient>();
            foreach (var g in groups.Skip(1))
            {
                var address = StripType(Value(g, "Final-Recipient")) ?? StripType(Value(g, "Original-Recipient"));
                if (address is not null)
                {
                    rcpts.Add(new ReportRecipient(address.Trim('<', '>'), (Value(g, "Action") ?? "").ToLowerInvariant(), Value(g, "Status") ?? "",
                        Value(g, "Diagnostic-Code")));
                }
            }

            return new ParsedReport(ReportKind.DeliveryStatus, rcpts, null, originalId, null, originalFrom, StripType(groups.FirstOrDefault() is { } h ? Value(h, "Reporting-MTA") : null));
        }

        return ParsedReport.None;
    }

    /// <summary>"rfc822; user@example.com" -> "user@example.com".</summary>
    private static string? StripType(string? v) => v is null ? null : v.Contains(';', StringComparison.Ordinal) ? v[(v.IndexOf(';', StringComparison.Ordinal) + 1)..].Trim() : v.Trim();

    private static string? Value(Dictionary<string, string> g, string name) => g.TryGetValue(name, out var v) ? v : null;

    /// <summary>Length from which further folded lines of a field are ignored; the longest one used is a diagnostic text.</summary>
    private const int MaxFieldLength = 8 * 1024;

    /// <summary>Field groups separated by blank lines (RFC 3464 2.1), with folded lines joined; the first value of a field wins.</summary>
    private static List<Dictionary<string, string>> Groups(string text)
    {
        var groups = new List<Dictionary<string, string>>();
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? last = null;
        // U+0000 cannot be stored: the report was refused for now and sent again for days (BUG-489).
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\0", "", StringComparison.Ordinal).Split('\n'))
        {
            if (line.Length == 0)
            {
                if (current.Count > 0)
                {
                    groups.Add(current);
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                last = null;
                continue;
            }

            if (line[0] is ' ' or '\t' && last is not null)
            {
                if (current[last].Length < MaxFieldLength)
                {
                    current[last] += " " + line.Trim(); // a copy each time: without a limit, minutes for a report folded into short lines (BUG-458)
                }

                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                last = line[..colon].Trim();
                current.TryAdd(last, line[(colon + 1)..].Trim());
            }
        }

        if (current.Count > 0)
        {
            groups.Add(current);
        }

        return groups;
    }

    private static HeaderList ParseHeaderBlock(string text) =>
        MimeMessage.Parse(Encoding.UTF8.GetBytes(text.TrimEnd() + "\r\n\r\n")).Root.Headers;
}

/// <summary>Thresholds of the abuse self-lock (PROMPT 2.4), platform-wide; env BM_ABUSE_*.</summary>
public sealed record AbuseOptions
{
    public TimeSpan Window { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Rates are only judged after this many external recipients in the window.</summary>
    public int MinSent { get; init; } = 20;

    public double MaxHardBounceRate { get; init; } = 0.10;
    public int MinComplaints { get; init; } = 3;
    public double MaxComplaintRate { get; init; } = 0.003;
}

/// <summary>
/// Sender reputation (PROMPT 2.4): hard bounces (immediate and late) and complaints of a user's external mail in
/// the last 24 hours; above the thresholds the user's sending is locked (web, SMTP submission) until an
/// administrator lifts it, so one compromised account cannot spoil the shared IPs for everyone.
/// </summary>
public sealed class SenderReputation(BlueMailDbContext db, AuditWriter audit, AbuseOptions options, ILogger<SenderReputation> log)
{
    public sealed record Stats(int Sent, int HardBounces, int Complaints);

    public async Task<Stats> StatsAsync(Guid user, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow - options.Window;
        var rows = await db.Database.SqlQuery<StatRow>($"""
            SELECT count(*)::int AS sent,
                   count(*) FILTER (WHERE r.status = 'BOUNCED' AND r.last_response ~ '^5\d\d 5\.1\.')::int AS bounced
            FROM mta.outbound_recipients r JOIN mta.outbound_messages m ON m.id = r.outbound_message_id
            WHERE m.sender_user_id = {user} AND m.created_at > {since} AND NOT m.is_notification
            """).ToListAsync(ct);
        // Of the late bounces also only those of addresses that do not exist: a full mailbox says nothing about the sender.
        var late = await db.FeedbackEvents.IgnoreQueryFilters().Where(e => e.SenderUserId == user && e.ReceivedAt > since
                && (e.Kind != FeedbackKind.AsyncBounce || e.Status!.StartsWith("5.1.")))
            .GroupBy(e => e.Kind).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var asyncBounces = late.FirstOrDefault(x => x.Key == FeedbackKind.AsyncBounce)?.Count ?? 0;
        var complaints = late.FirstOrDefault(x => x.Key == FeedbackKind.Complaint)?.Count ?? 0;
        return new Stats(rows[0].Sent, rows[0].Bounced + asyncBounces, complaints);
    }

    private sealed record StatRow(int Sent, int Bounced);

    /// <summary>Locks the user's sending when over a threshold. Returns true when it locked now.</summary>
    public async Task<bool> EvaluateAsync(Guid tenant, Guid user, CancellationToken ct)
    {
        var s = await StatsAsync(user, ct);
        string? reason = null;
        if (s.Sent >= options.MinSent && (double)s.HardBounces / s.Sent > options.MaxHardBounceRate)
        {
            reason = $"hard_bounce_rate:{s.HardBounces}/{s.Sent}";
        }
        else if (s.Complaints >= options.MinComplaints && (double)s.Complaints / Math.Max(1, s.Sent) > options.MaxComplaintRate)
        {
            reason = $"complaint_rate:{s.Complaints}/{s.Sent}";
        }

        if (reason is null)
        {
            return false;
        }

        // The lock is on the person's own mailbox (Exchange restricts the mailbox, docs/00 D38).
        var locked = await OwnMailbox(user).Where(m => m.SendingLockedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.SendingLockedAt, DateTimeOffset.UtcNow).SetProperty(x => x.SendingLockReason, reason), ct);
        if (locked == 0)
        {
            return false;
        }

        log.LogWarning("Sending locked for user {User}: {Reason}", user, reason);
        await audit.WriteAsync(new AuditEntry("sending.self_lock", AuditResult.Success, tenant, null, "system", Entity: "user", EntityId: user.ToString(),
            NewValueJson: System.Text.Json.JsonSerializer.Serialize(new { reason, s.Sent, s.HardBounces, s.Complaints })), ct);
        return true;
    }

    public Task<bool> IsLockedAsync(Guid user, CancellationToken ct) => OwnMailbox(user).AnyAsync(m => m.SendingLockedAt != null, ct);

    private IQueryable<Mailbox> OwnMailbox(Guid user) =>
        db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null);
}

/// <summary>
/// Late bounces and complaints arriving at MX (VERP return paths and the platform feedback address): mark the
/// recipient bounced, suppress hard-bounced or complaining addresses, count against the sender, and give the
/// sender the bounce in the Inbox.
/// </summary>
public sealed class FeedbackProcessor(IServiceProvider sp, BlueMailDbContext db, SenderReputation reputation, Verp verp, ILogger<FeedbackProcessor> log)
{
    /// <summary>Handles one report. <paramref name="target"/>: what a VERP return path named (null: the feedback address). Returns what was recorded.</summary>
    public Task<int> HandleAsync(byte[] raw, VerpTarget? target, CancellationToken ct) => HandleAsync(raw, target, [], ct);

    /// <summary>
    /// As above; <paramref name="authenticatedDomains"/>: the domains the report message itself is authenticated for (DKIM pass,
    /// SPF pass of the envelope sender). A report to the feedback address speaks only for recipients of those domains.
    /// <paramref name="contentRefused"/>: the policy of the report's From domain refuses it; what it says of our message counts, its text
    /// is shown to nobody.
    /// </summary>
    public async Task<int> HandleAsync(byte[] raw, VerpTarget? target, IReadOnlyCollection<string> authenticatedDomains, CancellationToken ct,
        string? authResultsJson = null, IReadOnlyDictionary<string, BlueMail.Domain.Mail.VirusStatus>? attachmentStatus = null, bool contentRefused = false)
    {
        var report = ReportParser.Parse(raw);
        OutboundMessage? msg = null;
        var verpMessage = target?.MessageId;
        if (verpMessage is { } id)
        {
            msg = await db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
        }
        else if (report.OriginalMessageId is { } rfcId)
        {
            var rcpt = report.OriginalRcpt?.ToLowerInvariant();
            var matches = db.OutboundMessages.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.RfcMessageId == rfcId && (rcpt == null || db.OutboundRecipients.IgnoreQueryFilters().Any(r => r.OutboundMessageId == m.Id && r.Rcpt.ToLower() == rcpt)));
            // The sender chooses the Message-ID, so two organisations may have used the same one: the newest was blamed, whoever sent the
            // message complained about (BUG-424). Our return path in the report names the message itself; without it, one organisation only.
            if (report.OriginalMailFrom is { } returnPath && verp.Decode(returnPath.Trim('<', '>', ' ')) is { } sent)
            {
                msg = await matches.FirstOrDefaultAsync(m => m.Id == sent, ct);
            }
            else if (await matches.Select(m => m.TenantId).Distinct().CountAsync(ct) == 1)
            {
                msg = await matches.OrderByDescending(m => m.CreatedAt).FirstOrDefaultAsync(ct);
            }
        }

        if (msg is null || report.Kind == ReportKind.None)
        {
            log.LogInformation("Feedback report not matched (kind {Kind}, VERP {Verp})", report.Kind, verpMessage);
            return 0;
        }

        // Who a report may speak for (BUG-185): only recipients of the message, and through a VERP return path only those of the
        // domain it was made for. Every recipient sees the return path; without this, one could suppress any address for the
        // organisation, or the other recipients, and count it all against the sender. Untagged (older) return paths count
        // only when the message went to one domain.
        var recipients = await db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == msg.Id).Select(r => r.Rcpt).ToListAsync(ct);
        var allowed = target switch
        {
            { DomainTag: { } tag } => recipients.Where(r => verp.TagMatches(msg.Id, Verp.DomainOf(r), tag)).ToHashSet(StringComparer.OrdinalIgnoreCase),
            not null when recipients.Select(Verp.DomainOf).Distinct().Count() == 1 => recipients.ToHashSet(StringComparer.OrdinalIgnoreCase),
            not null => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            // The feedback address has no return path to tie a report to a domain: anyone who saw the message (its Message-ID) could
            // send one naming another recipient and have that address suppressed (BUG-305). It speaks for the recipients of the
            // organisational domains the report is authenticated for, as a provider's feedback loop is.
            null => recipients.Where(r => SpeaksFor(authenticatedDomains, Verp.DomainOf(r))).ToHashSet(StringComparer.OrdinalIgnoreCase),
        };

        var recorded = 0;
        if (report.Kind == ReportKind.Feedback)
        {
            var named = report.OriginalRcpt?.Trim();
            var rcpt = allowed.FirstOrDefault(r => named == null || r.Equals(named, StringComparison.OrdinalIgnoreCase));
            if (rcpt is not null && report.FeedbackType is null or "abuse" or "fraud" or "virus")
            {
                recorded += await RecordAsync(msg, FeedbackKind.Complaint, rcpt, report.FeedbackType ?? "abuse", "complaint", report.ReportingMta, ct);
                await SuppressAsync(msg.TenantId, rcpt, "COMPLAINT", "ARF " + (report.FeedbackType ?? "abuse") + " from " + report.ReportingMta, null, ct);
            }
        }
        else
        {
            var told = new List<OutboundRecipient>();
            foreach (var r in report.Recipients.Where(r => r.Action == "failed" && r.Status.StartsWith('5') && allowed.Contains(r.Address)))
            {
                var row = await db.OutboundRecipients.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.OutboundMessageId == msg.Id && x.Rcpt.ToLower() == r.Address.ToLowerInvariant(), ct);
                if (row is null)
                {
                    continue;
                }

                // The same bounce again: nothing to do once its sender knows. When telling them failed, the MX answered "try later" and this
                // is that second try; it was taken for a repeat and the sender never learned of the bounce (BUG-497).
                if (await RecordAsync(msg, FeedbackKind.AsyncBounce, row.Rcpt, r.Status, r.Diagnostic, report.ReportingMta, ct) == 0 && row.DsnSentAt is not null)
                {
                    continue;
                }

                recorded++;
                told.Add(row);
                row.Status = RecipientDeliveryStatus.Bounced;
                row.LastResponse = Truncate($"{r.Status} (late bounce) {r.Diagnostic}", 1000);
                db.MailLog.Add(new Domain.Admin.MailLogEntry
                {
                    TenantId = msg.TenantId, Direction = Domain.Admin.MailDirection.Outbound, RfcMessageId = msg.RfcMessageId, EnvelopeFrom = msg.EnvelopeFrom,
                    Rcpt = row.Rcpt, Size = msg.Size, Status = Domain.Admin.MailLogStatus.Bounced, SmtpResponse = row.LastResponse, RemoteHost = Truncate(report.ReportingMta, 253),
                    OccurredAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync(ct);
                if (r.Status.StartsWith("5.1.", StringComparison.Ordinal))
                {
                    await SuppressAsync(msg.TenantId, row.Rcpt, "HARD_BOUNCE", row.LastResponse, TimeSpan.FromDays(90), ct);
                }
            }

            if (recorded > 0)
            {
                await TellAsync(report.Recipients.Where(r => told.Any(t => t.Rcpt.Equals(r.Address, StringComparison.OrdinalIgnoreCase))), DsnAction.Failed);
                foreach (var row in told)
                {
                    row.DsnSentAt ??= DateTimeOffset.UtcNow;
                    row.LockedUntil = null; // nor one owed for the refusal while sending
                }

                await db.SaveChangesAsync(ct);
            }
            else if (msg.NotifySuccess && await FirstReceiptAsync(msg, report.Recipients
                         .Where(r => r.Action is "delivered" or "relayed" or "expanded" && allowed.Contains(r.Address)).Select(r => r.Address), ct) is { } receipts)
            {
                // Outlook "Request a delivery receipt": the remote server's success notice is the receipt (RFC 3464), once for each
                // recipient it may speak for (BUG-362: any number of them went to the Inbox).
                try
                {
                    await TellAsync(report.Recipients.Where(r => r.Action is "delivered" or "relayed" or "expanded" && allowed.Contains(r.Address)), DsnAction.Delivered);
                }
                catch when (receipts.Length > 0)
                {
                    await sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase().KeyDeleteAsync(receipts); // not given: the remote server tries again (BUG-510)
                    throw;
                }

                return 1;
            }
        }

        if (recorded > 0 && msg.SenderUserId is { } user)
        {
            await reputation.EvaluateAsync(msg.TenantId, user, ct);
        }

        return recorded;

        async Task TellAsync(IEnumerable<ReportRecipient> about, DsnAction action) => await (contentRefused
            ? DeliverToSenderAsync(msg, await OwnNoticeAsync(msg, about, action, ct), null, null, ct, ours: true)
            : DeliverToSenderAsync(msg, raw, authResultsJson, attachmentStatus, ct));
    }

    /// <summary>
    /// Our own words for a report whose text may not be shown (BUG-1025): the recipients, which are ours, and the status code; nothing the
    /// sender of the report wrote.
    /// </summary>
    private async Task<byte[]> OwnNoticeAsync(OutboundMessage msg, IEnumerable<ReportRecipient> about, DsnAction action, CancellationToken ct)
    {
        var host = sp.GetRequiredService<BlueMail.Infrastructure.Configuration.BmSettings>().MailHostname;
        var subject = await db.Messages.IgnoreQueryFilters().Where(m => m.TenantId == msg.TenantId && m.RfcMessageId == msg.RfcMessageId
                && db.Mailboxes.IgnoreQueryFilters().Any(b => b.Id == m.MailboxId && b.OwnerId == msg.SenderUserId))
            .Select(m => m.Subject).FirstOrDefaultAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var rcpts = about.DistinctBy(r => r.Address, StringComparer.OrdinalIgnoreCase).Select(r =>
        {
            var digits = r.Status.Split('.');
            var status = digits.Length == 3 && digits.All(d => d.Length is > 0 and <= 3 && d.All(char.IsAsciiDigit)) ? r.Status : action == DsnAction.Failed ? "5.0.0" : "2.0.0";
            return new DsnRecipient(r.Address, action, status, null, $"{status} reported by the mail server of {Verp.DomainOf(r.Address)}", now);
        }).ToList();
        return DsnBuilder.Build(host, msg.EnvelopeFrom, msg.SenderLocale, subject ?? "", msg.RfcMessageId,
            msg.RfcMessageId is { } id ? $"Message-ID: <{id}>" : "", rcpts, msg.CreatedAt, $"dsn-r-{Guid.NewGuid():N}@{host}", now);
    }

    /// <summary>True when one of <paramref name="authenticated"/> is in the organisational domain of <paramref name="recipientDomain"/>.</summary>
    internal static bool SpeaksFor(IReadOnlyCollection<string> authenticated, string recipientDomain)
    {
        var psl = BlueMail.Auth.PublicSuffixList.Default;
        var org = psl.OrganizationalDomain(recipientDomain) ?? recipientDomain;
        return authenticated.Any(d => string.Equals(psl.OrganizationalDomain(d.ToLowerInvariant()) ?? d.ToLowerInvariant(), org, StringComparison.Ordinal));
    }

    private async Task<int> RecordAsync(OutboundMessage msg, FeedbackKind kind, string rcpt, string? status, string? detail, string? reporter, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.feedback_events (tenant_id, sender_user_id, outbound_message_id, kind, rcpt, status, detail, reporter_domain, received_at)
            VALUES ({msg.TenantId}, {msg.SenderUserId}, {msg.Id}, {(kind == FeedbackKind.Complaint ? "COMPLAINT" : "ASYNC_BOUNCE")}, {rcpt.ToLowerInvariant()},
                    {Truncate(status, 20)}, {Truncate(detail, 1000)}, {Truncate(reporter, 253)}, now())
            ON CONFLICT (outbound_message_id, rcpt, kind) DO NOTHING
            """, ct);

    private Task SuppressAsync(Guid tenant, string address, string reason, string? detail, TimeSpan? ttl, CancellationToken ct)
    {
        DateTimeOffset? expires = ttl is { } t ? DateTimeOffset.UtcNow + t : null;
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.suppressions (tenant_id, address, reason, detail, created_at, expires_at)
            VALUES ({tenant}, {address.ToLowerInvariant()}, {reason}, {Truncate(detail, 1000)}, now(), {expires})
            ON CONFLICT (tenant_id, address) DO UPDATE SET reason = excluded.reason, detail = excluded.detail, expires_at = excluded.expires_at,
                created_at = excluded.created_at
            WHERE excluded.expires_at IS NULL OR mta.suppressions.expires_at IS NOT NULL
            """, ct); // an entry that ends never takes the place of one that does not
    }

    /// <summary>
    /// The marks set (kept 30 days) when a success notice names a recipient not reported delivered before; null when it names none.
    /// Empty without Valkey.
    /// </summary>
    private async Task<StackExchange.Redis.RedisKey[]?> FirstReceiptAsync(OutboundMessage msg, IEnumerable<string> delivered, CancellationToken ct)
    {
        var valkey = sp.GetService<StackExchange.Redis.IConnectionMultiplexer>();
        var first = false;
        var marks = new List<StackExchange.Redis.RedisKey>();
        foreach (var rcpt in delivered.Select(r => r.ToLowerInvariant()).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var mark = (StackExchange.Redis.RedisKey)$"bm:dsnok:{msg.Id:N}:{rcpt}";
            if (valkey is null)
            {
                first = true;
            }
            else if (await valkey.GetDatabase().StringSetAsync(mark, "1", TimeSpan.FromDays(30), StackExchange.Redis.When.NotExists))
            {
                first = true;
                marks.Add(mark);
            }
        }

        return first ? [.. marks] : null;
    }

    /// <summary>
    /// The remote server's own bounce goes to the sender's Inbox, so they see why (once per message). It is mail from outside: it
    /// keeps what the MX found ("{}" = nothing proven when there is nothing), never the "from inside" of no results (BUG-362).
    /// </summary>
    private async Task DeliverToSenderAsync(OutboundMessage msg, byte[] raw, string? authResultsJson,
        IReadOnlyDictionary<string, BlueMail.Domain.Mail.VirusStatus>? attachmentStatus, CancellationToken ct, bool ours = false)
    {
        if (msg.SenderUserId is not { } user || msg.IsNotification)
        {
            return;
        }

        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().Where(m => m.TenantId == msg.TenantId && m.OwnerId == user && m.DeletedAt == null && m.LockedAt == null)
            .Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
        if (mailbox is null)
        {
            return;
        }

        await OutgoingDispatcher.DeliverRawAsync(sp.GetRequiredService<PgMailStore>(), msg.TenantId, raw,
            new MailboxDelivery(mailbox.Value, [SystemLabels.Inbox, SystemLabels.CategoryUpdates]), ct, ours ? null : authResultsJson ?? "{}", attachmentStatus);
    }

    private static string? Truncate(string? s, int max) => TextCut.At(s, max);
}
