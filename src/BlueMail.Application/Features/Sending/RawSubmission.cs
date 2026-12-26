using System.Globalization;
using System.Text;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Application.Features.MailAccess;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Sending;

/// <summary>The answer to give the SMTP client: positive only after everything is durably stored (PROMPT 2.1 step 8).</summary>
public sealed record SubmissionReply(int Code, string Enhanced, string Text)
{
    public static SubmissionReply Accepted(string id) => new(250, "2.0.0", "Accepted as <" + id + ">");
}

/// <summary>
/// Mail sent by a mail program through SMTP submission (PROMPT 2.2, RFC 6409): the same checks and steps as the web
/// dispatcher - From must be an address the user may use, tenant policies, a Sent copy, direct delivery (with the
/// recipient's rules) for our recipients, DKIM-signed queue rows for the others. Message-ID and Date are added when the
/// program left them out; Bcc never reaches recipients.
/// </summary>
public sealed class RawSubmission(IServiceProvider sp, BlueMailDbContext db, PgMailStore store, IMailStore stores, SenderPolicy senders, PolicyService policies,
    RecipientResolver resolver, BmSettings settings, ILogger<RawSubmission> log)
{
    /// <summary>
    /// The largest header taken: what DKIM signing reads, less room for the fields added on the way. A larger one failed while signing
    /// and was answered "try again later", which the mail program did for ever (BUG-476).
    /// </summary>
    public const int MaxHeaderBytes = BlueMail.Dkim.RawMessage.MaxHeaderBytes - (64 * 1024);

    public async Task<SubmissionReply> SubmitAsync(MailLogin login, IReadOnlyList<string> recipients, Stream message, CancellationToken ct)
    {
        // The message, the recipients' copy, the signed copy and the Sent copy are in memory at once (BUG-272).
        using var memory = await Scanning.MessageMemory.ReserveAsync(message.Length * 4, ct);
        message.Position = 0;
        var raw = new byte[message.Length];
        await message.ReadExactlyAsync(raw, ct);
        var headerEnd = raw.AsSpan().IndexOf("\r\n\r\n"u8);
        if ((headerEnd < 0 ? raw.Length : headerEnd) > MaxHeaderBytes)
        {
            return new SubmissionReply(552, "5.3.4", "The message header is too large");
        }

        var parsed = MimeMessage.Parse(raw);
        if (parsed.SingleFrom is null) // a second From line would go out unchecked (BUG-179)
        {
            return new SubmissionReply(550, "5.6.0", "The message needs exactly one From address");
        }

        var from = parsed.From[0].Address.Trim();
        MailboxAccess access;
        try
        {
            access = await stores.OpenAsync(login.TenantId, login.UserId, null, ct);
        }
        catch (MailboxAccessDeniedException)
        {
            return new SubmissionReply(550, "5.7.1", "No mailbox for this account");
        }

        if (await store.WouldExceedQuotaAsync(access, raw.Length, ct))
        {
            return new SubmissionReply(552, "5.2.2", "Mailbox full: the Sent copy does not fit; delete some mail"); // BUG-220
        }

        var options = await senders.OptionsAsync(access, ct);
        var fromOption = options.FirstOrDefault(o => o.Address.Equals(from, StringComparison.OrdinalIgnoreCase));
        if (fromOption is null)
        {
            return new SubmissionReply(550, "5.7.1", "Not allowed to send as " + from);
        }

        // The shared mailbox's own switch for mail programs (P-MAIL-21); its members still write from it on the web.
        if (fromOption.Kind is "shared" or "onBehalf" && await db.Mailboxes.IgnoreQueryFilters().AnyAsync(b => b.TenantId == login.TenantId && !b.ImapEnabled && b.DeletedAt == null
                && b.OwnerKind == MailboxOwnerKind.Shared && db.SharedMailboxes.IgnoreQueryFilters().Any(s => s.Id == b.OwnerId && s.Email == fromOption.Address && s.DeletedAt == null), ct))
        {
            return new SubmissionReply(550, "5.7.1", "Mail programs may not send as " + from + "; use BlueMail on the web");
        }

        // Sender is shown as "<Sender> on behalf of <From>": it must be an address the user may use as well (BUG-179).
        var senderLines = parsed.Headers.All("Sender").Count();
        if (senderLines > 1 || (senderLines == 1 && (parsed.Sender.Count != 1
                                                     || !options.Any(o => o.Address.Equals(parsed.Sender[0].Address.Trim(), StringComparison.OrdinalIgnoreCase)))))
        {
            return new SubmissionReply(550, "5.7.1", "Not allowed to name this Sender");
        }

        // "Send on behalf" only: the mail says who sent it, the user's own address in Sender, as the web does. Without it a
        // member allowed only on behalf would send as the shared mailbox (BUG-206).
        if (fromOption.Kind == "onBehalf"
            && (senderLines != 1 || !options.Any(o => o.Kind is "primary" or "alias" && o.Address.Equals(parsed.Sender[0].Address.Trim(), StringComparison.OrdinalIgnoreCase))))
        {
            return new SubmissionReply(550, "5.7.1", "Sending on behalf of " + from + " needs your own address in Sender");
        }

        if (await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == login.TenantId && t.Status == BlueMail.Domain.Tenants.TenantStatus.Suspended, ct))
        {
            return new SubmissionReply(554, "5.7.1", "Sending is suspended for this organisation");
        }

        if (await sp.GetRequiredService<SenderReputation>().IsLockedAsync(login.UserId, ct))
        {
            return new SubmissionReply(550, "5.7.1", "Sending from this account is paused (too many bounces or complaints); ask your administrator");
        }

        // The organisation's daily sending limit (BUG-122), in recipients, shared with the web.
        if (await sp.GetRequiredService<TenantSendingLimit>().ReserveAsync(login.TenantId, login.UserId,
                recipients.Count + await sp.GetRequiredService<Admin.Directory.GroupPosting>().CountOutsideMembersAsync(recipients, ct), 0, ct) is { } limited)
        {
            return new SubmissionReply(550, "5.7.1", limited == "personal_daily_send_limit"
                ? "This account's daily sending limit is reached; try again tomorrow"
                : "The organisation's daily sending limit is reached; try again tomorrow");
        }

        // Tenant policies (PROMPT 7.4): message size, blocked file types.
        var unit = await policies.OrgUnitOfAsync(login.UserId, ct);
        var maxMb = await policies.IntAsync(login.TenantId, unit, PolicyKeys.MaxMessageSizeMb, ct);
        if (raw.LongLength > maxMb * 1024L * 1024)
        {
            return new SubmissionReply(552, "5.3.4", "Message larger than the organisation allows");
        }

        var blocked = await policies.ListAsync(login.TenantId, unit, PolicyKeys.BlockedExtensions, ct);
        var names = parsed.Root.Walk().Where(p => p.FileName is not null).Select(p => p.FileName!);
        if (names.Any(n => PolicyService.ExtensionBlocked(blocked, n)))
        {
            return new SubmissionReply(550, "5.7.1", "Attachment type not allowed by the organisation");
        }

        // Dangerous content (BUG-264): the web scans every upload, the MX every message; mail from a mail program reached our own
        // people (and other organisations here) directly without either. Same parts and same refusal as the MX.
        var scan = await Scanning.MessageScan.ScanAsync(sp.GetRequiredService<BlueMail.Scanner.IFileScanner>(), parsed, raw, ct);
        if (scan.Malicious is { } finding)
        {
            return new SubmissionReply(554, "5.7.1", "Message contains dangerous content (" + finding.Code + ")");
        }

        // Message-ID and Date (RFC 6409 8.3): added by the MSA when missing.
        var rfcId = parsed.MessageId?.Trim('<', '>');
        var extra = new StringBuilder();
        if (string.IsNullOrEmpty(rfcId))
        {
            rfcId = Guid.NewGuid().ToString("N") + "@" + settings.MailHostname;
            extra.Append("Message-ID: <").Append(rfcId).Append(">\r\n");
        }

        if (parsed.Headers["Date"] is null)
        {
            extra.Append("Date: ").Append(DateTimeOffset.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture)).Append("\r\n");
        }

        var forSent = extra.Length == 0 ? raw : [.. Encoding.ASCII.GetBytes(extra.ToString()), .. raw];
        var forRecipients = WithoutHeader(forSent, "Bcc");

        // A group's posting rules hold for mail from inside too (BUG-190): a refused group refuses the message, before anything is stored.
        var posting = sp.GetRequiredService<Admin.Directory.GroupPosting>();
        var moderated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Another organisation here applies its own inbound policies (BUG-262); a refusal refuses the message, as its MX would.
        var otherTenant = sp.GetRequiredService<OtherTenantInbound>();
        var verdicts = new Dictionary<string, OtherTenantVerdict>(StringComparer.OrdinalIgnoreCase);
        foreach (var rcpt in recipients.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var resolved = await resolver.ResolveAsync(rcpt, raw.Length, ct);
            if (resolved.Status == RecipientStatus.Ok)
            {
                var verdict = await otherTenant.CheckAsync(login.TenantId, resolved, parsed, new MemoryStream(raw, writable: false), ct);
                if (verdict.Refusal is { } refusal)
                {
                    return new SubmissionReply(int.Parse(refusal[..3], CultureInfo.InvariantCulture), refusal[4..9], refusal[10..] + ": " + rcpt);
                }

                verdicts[rcpt] = verdict;
            }

            if (resolved is { Status: RecipientStatus.Ok, GroupId: { } gid } group)
            {
                switch (await posting.CheckAsync(group.TenantId, gid, from, ct))
                {
                    case Admin.Directory.PostingDecision.Refuse:
                        return new SubmissionReply(550, "5.7.1", "Not allowed to post to " + rcpt);
                    case Admin.Directory.PostingDecision.Moderate:
                        moderated.Add(rcpt);
                        break;
                }
            }
        }

        // Before the Sent copy, which said "sent" of a message this refuses (BUG-509).
        var routing = await sp.GetRequiredService<RoutingEngine>().EvaluateAsync(login.TenantId, BlueMail.Domain.Tenants.RoutingDirection.Outbound,
            new RoutedMessage(from, recipients, parsed.Subject, parsed.HasFiles(new MemoryStream(raw, writable: false))), ct);
        if (routing.Any(a => a.Type == "REJECT"))
        {
            return new SubmissionReply(550, "5.7.1", "Blocked by the organisation's policy");
        }

        // From here on the message is ours: a program that hangs up now does not leave it half delivered.
        ct = CancellationToken.None;
        var failed = new List<DsnRecipient>();
        var reached = 0;
        Exception? stuck = null;

        // 1. Sent copy (once: a retried submission or the client's own IMAP APPEND to Sent does not duplicate it).
        if (!await SharedSentCopies.InSentAsync(db, store, login.TenantId, access.MailboxId, rfcId, ct))
        {
            await OutgoingDispatcher.DeliverRawAsync(store, login.TenantId, forSent, new MailboxDelivery(access.MailboxId, [SystemLabels.Sent], Seen: true), ct,
                attachmentStatus: scan.Statuses);
            await sp.GetRequiredService<Contacts.ContactRecorder>().RecordSentAsync(login.TenantId, login.UserId,
                parsed.To.Concat(parsed.Cc).Concat(parsed.Bcc).Select(a => new MailboxAddress(a.Name, a.Address)), ct);
        }

        // 2. Our recipients get it directly, through their own rules; the rest go to the outbound queue.
        var external = new List<string>();
        var waiting = new List<string>();
        foreach (var rcpt in recipients.Concat(routing.Where(a => a.Type == "BCC" && a.Address is not null).Select(a => a.Address!)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var r = await OutgoingDispatcher.FitsAlreadyAsync(db, await resolver.ResolveAsync(rcpt, forRecipients.Length, ct), rfcId, own: access.MailboxId, ct);
            if (r.Status == RecipientStatus.NotOurDomain)
            {
                if (!external.Contains(rcpt, StringComparer.OrdinalIgnoreCase)) // an outside member of a group before it
                {
                    external.Add(rcpt);
                }

                continue;
            }

            if (r.Status == RecipientStatus.NotYetProvisioned)
            {
                waiting.Add(rcpt); // accepted at RCPT, and BlueID went away since: tried again, as from the web
                continue;
            }

            if (r.Status != RecipientStatus.Ok)
            {
                // Accepted at RCPT, where the size was not known yet, or turned off since: the sender hears of it, as from the web.
                var (status, text) = OutgoingDispatcher.RefusalOf(r.Status);
                if (recipients.Contains(rcpt, StringComparer.OrdinalIgnoreCase))
                {
                    failed.Add(new DsnRecipient(rcpt, DsnAction.Failed, status, settings.MailHostname, text, DateTimeOffset.UtcNow));
                }
                else
                {
                    // The archive address of a routing rule is not the sender's business.
                    await OutgoingDispatcher.LogAsync(db, login.TenantId, rfcId, from, rcpt, forRecipients.Length, MailDirection.Internal, MailLogStatus.Bounced, text, ct);
                }

                continue;
            }

            var verdict = verdicts.GetValueOrDefault(rcpt) ?? new OtherTenantVerdict(null, false, r.MailboxIds, [], r.ExternalMembers ?? []); // a routing BCC: no other tenant's rule
            external.AddRange(verdict.ExternalCopies.Where(x => !external.Contains(x, StringComparer.OrdinalIgnoreCase)));
            if (verdict.Quarantine)
            {
                await posting.HoldAsync(r.TenantId, forRecipients, from, from, parsed.Subject, verdict.Mailboxes.ToList(), ct, reason: OtherTenantInbound.RoutingReason,
                    outside: verdict.OutsideMembers);
                await OutgoingDispatcher.LogAsync(db, login.TenantId, rfcId, from, rcpt, forRecipients.Length, MailDirection.Internal, MailLogStatus.Quarantined,
                    "250 2.0.0 held by the recipient's organisation", ct);
                continue;
            }

            if (moderated.Contains(rcpt))
            {
                await posting.HoldAsync(r.TenantId, forRecipients, from, from, parsed.Subject, r.MailboxIds.ToList(), ct, outside: r.ExternalMembers);
                await OutgoingDispatcher.LogAsync(db, login.TenantId, rfcId, from, rcpt, forRecipients.Length, MailDirection.Internal, MailLogStatus.Quarantined,
                    "250 2.0.0 held for the group's moderator", ct);
                continue;
            }

            external.AddRange(verdict.OutsideMembers.Where(x => !external.Contains(x, StringComparer.OrdinalIgnoreCase)));
            var missed = false;
            foreach (var mb in verdict.Mailboxes)
            {
                try
                {
                    // Mail to myself: my Sent copy and the program's draft have this Message-ID too (as BUG-120 on the web).
                    if (mb == access.MailboxId ? await SharedSentCopies.CameInAsync(db, store, r.TenantId, mb, rfcId, ct) : await OutgoingDispatcher.HasMessageAsync(db, r.TenantId, mb, rfcId, ct))
                    {
                        continue;
                    }

                    var rules = sp.GetRequiredService<Rules.MailboxRules>();
                    var s = new MemoryStream(forRecipients, writable: false);
                    var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
                    var incoming = new Rules.IncomingMessage(facts, forRecipients, from, DateTimeOffset.UtcNow, IsSpam: false, SpamIsFinal: false);
                    var plan = await rules.PlanAsync(r.TenantId, mb, [rcpt], incoming, ct);
                    s.Position = 0;
                    var stored = await store.DeliverAsync(new DeliveryRequest(r.TenantId, s, facts, [plan.Delivery], incoming.ReceivedAt, AttachmentStatus: scan.Statuses), ct);
                    await rules.AfterDeliveryAsync(r.TenantId, mb, plan, incoming, stored[0].ThreadId, stored[0].MessageId);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Submission from {User}: mailbox {Mailbox} did not take the message", login.Email, mb);
                    db.ChangeTracker.Clear();
                    stuck ??= ex;
                    missed = true;
                }
            }

            if (missed)
            {
                const string problem = "451 4.3.0 The mailbox could not take the message";
                failed.Add(new DsnRecipient(rcpt, DsnAction.Failed, "4.3.0", settings.MailHostname, problem, DateTimeOffset.UtcNow));
                continue;
            }

            reached++;
            await OutgoingDispatcher.LogAsync(db, login.TenantId, rfcId, from, rcpt, forRecipients.Length, MailDirection.Internal, MailLogStatus.Delivered,
                "250 2.0.0 delivered internally", ct);
        }

        // Not twice to the same person when a program submits again. By recipient: a program that sends one message in parts (too many
        // recipients for one transaction, Bcc on its own) got a 250 for each part, and the outside recipients of all but the first
        // never got it (BUG-502).
        if (external.Count + waiting.Count > 0)
        {
            var queued = await db.OutboundMessages.IgnoreQueryFilters().Where(m => m.TenantId == login.TenantId && m.RfcMessageId == rfcId && (m.SenderUserId == login.UserId || m.SenderUserId == null))
                .Join(db.OutboundRecipients.IgnoreQueryFilters(), m => m.Id, x => x.OutboundMessageId, (_, x) => x.Rcpt).ToListAsync(ct);
            external.RemoveAll(x => queued.Contains(x, StringComparer.OrdinalIgnoreCase));
            foreach (var rcpt in waiting.Where(x => !queued.Contains(x, StringComparer.OrdinalIgnoreCase)))
            {
                // The archive address of a routing rule is not the sender's business: no notice about it.
                Guid? sender = recipients.Contains(rcpt, StringComparer.OrdinalIgnoreCase) ? login.UserId : null;
                await sp.GetRequiredService<Rules.SystemMail>().QueueNotReadyAsync(login.TenantId, sender, from, rcpt,
                    await OutgoingDispatcher.SignAsync(sp, login.TenantId, from, forRecipients, ct), notification: false, null, rfcId, ct);
            }
        }

        if (external.Count > 0)
        {
            var footer = await policies.TextAsync(login.TenantId, unit, PolicyKeys.OutboundFooter, ct);
            var outgoing = string.IsNullOrWhiteSpace(footer) ? forRecipients : WithFooter(forRecipients, footer);
            var signed = await OutgoingDispatcher.SignAsync(sp, login.TenantId, from, outgoing, ct);
            await OutgoingDispatcher.QueueAsync(sp, login.TenantId, null, login.UserId, from, rfcId, signed, external, ct);
        }

        try
        {
            await SharedSentCopies.StoreAsync(db, store, access, from, rfcId, forSent, scan.Statuses, ct);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Submission from {User}: the shared mailbox {From} did not take its Sent copy", login.Email, from); // the message is on its way
            db.ChangeTracker.Clear();
        }

        // One mailbox that fails keeps nobody else from their copy (BUG-508). Nobody reached: the program tries again. Otherwise the message
        // is accepted and its sender hears about that recipient, as from any other server.
        if (stuck is not null && reached == 0 && external.Count == 0 && waiting.Count == 0)
        {
            throw new InvalidOperationException("No recipient's mailbox took the message", stuck);
        }

        foreach (var f in failed)
        {
            await OutgoingDispatcher.LogAsync(db, login.TenantId, rfcId, from, f.Address, forRecipients.Length, MailDirection.Internal, MailLogStatus.Bounced, f.DiagnosticCode, ct);
        }

        if (failed.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            var id = $"dsn-f-{Guid.NewGuid():N}@{settings.MailHostname}";
            var locale = await db.Users.IgnoreQueryFilters().Where(u => u.Id == login.UserId).Select(u => u.Locale).FirstOrDefaultAsync(ct);
            var notice = DsnBuilder.Build(settings.MailHostname, login.Email, locale, parsed.Subject ?? "", rfcId, DsnBuilder.HeadersOf(forSent), failed, now, id, now);
            await OutgoingDispatcher.DeliverRawAsync(store, login.TenantId, notice, new MailboxDelivery(access.MailboxId, [SystemLabels.Inbox, SystemLabels.CategoryPrimary]), ct);
        }

        return SubmissionReply.Accepted(rfcId);
    }

    /// <summary>The header block without every occurrence of a field (folded lines included); the body untouched.</summary>
    public static byte[] WithoutHeader(byte[] raw, string field)
    {
        var text = Encoding.Latin1.GetString(raw);
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0)
        {
            return raw;
        }

        var lines = text[..(end + 2)].Split("\r\n");
        var sb = new StringBuilder();
        var skipping = false;
        foreach (var line in lines.Take(lines.Length - 1))
        {
            if (line.Length > 0 && line[0] is ' ' or '\t')
            {
                if (!skipping)
                {
                    sb.Append(line).Append("\r\n");
                }

                continue;
            }

            skipping = line.StartsWith(field + ":", StringComparison.OrdinalIgnoreCase);
            if (!skipping)
            {
                sb.Append(line).Append("\r\n");
            }
        }

        return Encoding.Latin1.GetBytes(sb + text[(end + 2)..]);
    }

    /// <summary>
    /// The mandatory footer for mail leaving the organisation (policy outbound_footer) on an arbitrary MIME message: the
    /// original body becomes the first part of a multipart/mixed, the footer a text part after it.
    /// </summary>
    public static byte[] WithFooter(byte[] raw, string footer)
    {
        var text = Encoding.Latin1.GetString(raw);
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0)
        {
            return raw;
        }

        var outer = new StringBuilder();
        var inner = new StringBuilder();
        var current = outer;
        foreach (var line in text[..end].Split("\r\n"))
        {
            if (line.Length == 0 || line[0] is not (' ' or '\t'))
            {
                current = line.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) ? inner
                    : line.StartsWith("MIME-Version:", StringComparison.OrdinalIgnoreCase) ? null! : outer;
            }

            current?.Append(line).Append("\r\n");
        }

        if (inner.Length == 0)
        {
            inner.Append("Content-Type: text/plain; charset=us-ascii\r\n");
        }

        var boundary = "=_bm_footer_" + Guid.NewGuid().ToString("N");
        var footerB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(footer + "\r\n"), Base64FormattingOptions.InsertLineBreaks);
        var result = outer + "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"" + boundary + "\"\r\n\r\n"
                     + "--" + boundary + "\r\n" + inner + "\r\n" + text[(end + 4)..].TrimEnd('\r', '\n') + "\r\n"
                     + "--" + boundary + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\nContent-Disposition: inline\r\n\r\n"
                     + footerB64 + "\r\n--" + boundary + "--\r\n";
        return Encoding.Latin1.GetBytes(result);
    }
}
