using System.Text.Json;
using BlueMail.Dkim;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BlueMail.Application.Features.Sending;

/// <summary>
/// Submits due sends (PROMPT 2.2 steps 3-4). A send is claimed with one conditional UPDATE (UNDO_WINDOW/SCHEDULED
/// -> SUBMITTING, SKIP LOCKED), then every step is idempotent and keyed by the send's fixed Message-ID: the Sent
/// copy, each internal mailbox, and the outbound queue row (unique per outgoing id). A process killed at any
/// point leaves the row SUBMITTING; after the lease it is claimed again and only the missing steps run.
/// </summary>
public sealed class OutgoingDispatcher(IServiceScopeFactory scopes, BmSettings settings, ILogger<OutgoingDispatcher> log)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>
    /// About ten hours of trying, a lease each. One that failed for good (its text lost from storage, or one that ends the process) was
    /// taken every two minutes for ever, and its sender only saw it "being sent" (BUG-496).
    /// </summary>
    internal const int MaxAttempts = 300;

    /// <summary>About an hour: then a mailbox here that still cannot take the message is one more recipient its sender hears about.</summary>
    internal const int MaxMailboxAttempts = 30;

    /// <summary>Processes due sends until none is left; returns how many were handled.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var handled = 0;
        while (!ct.IsCancellationRequested && await ProcessOneAsync(ct))
        {
            handled++;
        }

        return handled;
    }

    private async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        if (await scope.ServiceProvider.GetRequiredService<PgMailStore>().ClaimDueSendAsync(Lease, ct) is not { } id)
        {
            return false;
        }

        var row = await db.Outgoing.IgnoreQueryFilters().AsNoTracking().FirstAsync(o => o.Id == id, ct);
        try
        {
            if (row.Attempts > MaxAttempts)
            {
                throw new ComposeException("send_failed");
            }

            await SubmitAsync(scope.ServiceProvider, row, ct);
            await db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id && o.Status == OutgoingStatus.Submitting)
                .ExecuteUpdateAsync(o => o.SetProperty(x => x.Status, OutgoingStatus.Submitted).SetProperty(x => x.SubmittedAt, DateTimeOffset.UtcNow)
                    .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
        }
        catch (ComposeException e)
        {
            // Permanent problem with the draft itself (e.g. sender lost the right to an address): stop, tell the user via status.
            log.LogWarning("Send {Id} failed: {Code}", id, e.Code);
            await db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == id)
                .ExecuteUpdateAsync(o => o.SetProperty(x => x.Status, OutgoingStatus.Failed).SetProperty(x => x.Error, e.Code).SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);

            // The message goes back to Drafts (as a cancelled schedule does), where its sender sees it, instead of staying in
            // Scheduled for ever; the reason stays in mail.outgoing.error.
            if (await db.Drafts.IgnoreQueryFilters().AsNoTracking().Where(d => d.Id == row.DraftId && d.DeletedAt == null)
                    .Select(d => new { d.MailboxId, d.MessageId }).FirstOrDefaultAsync(ct) is { MessageId: { } message } draft)
            {
                await scope.ServiceProvider.GetRequiredService<PgMailStore>().ApplyAsync(PgMailStore.SystemAccess(row.TenantId, draft.MailboxId), [message],
                    new MessageChange { AddSystem = [SystemLabels.Drafts], RemoveSystem = [SystemLabels.Scheduled] }, ct);
            }
        }

        // Transient errors (database, S3) propagate: the row stays SUBMITTING and is retried after the lease.
        return true;
    }

    private async Task SubmitAsync(IServiceProvider sp, Outgoing o, CancellationToken ct)
    {
        var db = sp.GetRequiredService<BlueMailDbContext>();
        var stores = sp.GetRequiredService<IMailStore>();
        var store = sp.GetRequiredService<PgMailStore>();
        var composer = sp.GetRequiredService<MimeComposer>();
        var senders = sp.GetRequiredService<SenderPolicy>();
        MailboxAccess access;
        try
        {
            access = await stores.OpenAsync(o.TenantId, o.UserId, o.MailboxId == Guid.Empty ? null : o.MailboxId, ct);
        }
        catch (MailboxAccessDeniedException)
        {
            throw new ComposeException("mailbox_gone");
        }

        // The send reads the draft of this mailbox, stores the Sent copy and removes the draft: a member who kept only "send as" since
        // it was queued failed half way with an access error, and the row came back after every lease for ever (BUG-412).
        if ((access.Rights & (MailboxRights.Read | MailboxRights.Write)) != (MailboxRights.Read | MailboxRights.Write))
        {
            throw new ComposeException("mailbox_access_reduced");
        }

        if (await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == o.TenantId && t.Status == BlueMail.Domain.Tenants.TenantStatus.Suspended, ct))
        {
            throw new ComposeException("tenant_suspended"); // a suspended tenant stops sending (PROMPT 7.1)
        }

        // Scheduled mail of someone turned off at BlueID, or whose mail licence went, since it was queued does not go out.
        if (await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == o.UserId && u.Status != BlueMail.Domain.Identity.UserStatus.Active, ct))
        {
            throw new ComposeException("account_disabled");
        }

        if (await db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == o.TenantId && m.OwnerId == o.UserId && m.OwnerKind == MailboxOwnerKind.User
                                                                  && m.DeletedAt == null && m.LockedAt != null, ct))
        {
            throw new ComposeException("mailbox_locked");
        }

        if (await sp.GetRequiredService<SenderReputation>().IsLockedAsync(o.UserId, ct))
        {
            throw new ComposeException("sending_locked"); // abuse self-lock (PROMPT 2.4)
        }

        var draft = await db.Drafts.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == o.DraftId, ct) ?? throw new ComposeException("draft_not_found");
        var state = JsonSerializer.Deserialize<DraftState>(draft.State, DraftState.Json)!;
        if (!await senders.MayUseAsync(access, o.FromAddress, ct))
        {
            throw new ComposeException("from_not_allowed");
        }

        var date = o.ClaimedAt ?? o.SendAt;
        var rfcId = o.RfcMessageId.Trim('<', '>');
        // The recipients' copy (also as it was before S/MIME), the Sent copy and the signed copy are in memory at once, next to the
        // delivery worker's in the same process (BUG-273): files grow by a third in base64.
        using var memory = await Scanning.MessageMemory.ReserveAsync(
            (state.Html.Length * 2L + await composer.EmbeddedBytesAsync(access, state, ct) * 4 / 3) * 4, ct);
        // Bcc never appears in what recipients get; the Sent copy keeps it (like every mail client).
        var forRecipients = await composer.BuildAsync(access, state with { From = o.FromAddress }, rfcId, date, includeBcc: false, makeLinks: true, ct);
        var forSent = await composer.BuildAsync(access, state with { From = o.FromAddress }, rfcId, date, includeBcc: true, makeLinks: true, ct);
        // Blocked file types as the policy is now, not when the send was queued (BUG-381): scheduled mail waits for days. Every
        // file of the message, inside attached messages too, as on the submission port; before S/MIME hides the names.
        var policies = sp.GetRequiredService<Admin.Policies.PolicyService>();
        var blocked = await policies.ListAsync(o.TenantId, await policies.OrgUnitOfAsync(o.UserId, ct), Admin.Policies.PolicyKeys.BlockedExtensions, ct);
        if (blocked.Count > 0 && MimeMessage.Parse(new MemoryStream(forRecipients, writable: false)).Root.Walk()
                .Any(p => p.FileName is { } name && Admin.Policies.PolicyService.ExtensionBlocked(blocked, name)))
        {
            throw new ComposeException("attachment_type_blocked");
        }

        var plain = forRecipients;
        var smime = await sp.GetRequiredService<SecureMail.SmimeSending>().PlanAsync(access, state with { From = o.FromAddress }, ct);
        if (smime is not null)
        {
            // Signed and/or encrypted (docs/00 D44); the Sent copy too, encrypted also to the sender.
            forRecipients = SecureMail.SmimeSending.Apply(smime, forRecipients);
            forSent = SecureMail.SmimeSending.Apply(smime, forSent);
        }

        // Every copy stored here carries the scan of its files (BUG-267): unscanned they lost a "suspicious" warning, and a file the
        // known-malware list has named since its upload would reach our recipients. The Sent copy has the same parts.
        var scan = await Scanning.MessageScan.ScanAsync(sp.GetRequiredService<BlueMail.Scanner.IFileScanner>(),
            MimeMessage.Parse(new MemoryStream(forRecipients, writable: false)), forRecipients, ct);
        if (scan.Malicious is not null)
        {
            throw new ComposeException("attachment_infected");
        }

        // Outbound routing rules (PROMPT 7.4): REJECT stops the send, BCC adds an archive copy.
        // Before the Sent copy, which said "sent" of a message this refuses (BUG-558).
        var routingActions = await sp.GetRequiredService<BlueMail.Application.Features.Admin.Policies.RoutingEngine>().EvaluateAsync(o.TenantId, BlueMail.Domain.Tenants.RoutingDirection.Outbound,
            new BlueMail.Application.Features.Admin.Policies.RoutedMessage(o.FromAddress, state.AllRecipients.Select(r => r.Address).ToList(), state.Subject, state.Attachments.Any(a => a.GoesWith(state.Html) && (!a.Inline || state.PlainText))), ct);
        if (routingActions.Any(a => a.Type == "REJECT"))
        {
            throw new ComposeException("blocked_by_policy");
        }

        // 1. Sent copy, threaded with the conversation it answers.
        if (!await HasMessageAsync(db, o.TenantId, o.MailboxId, rfcId, ct))
        {
            await DeliverRawAsync(store, o.TenantId, forSent, new MailboxDelivery(o.MailboxId, [SystemLabels.Sent], Seen: true,
                ExtraLabelIds: state.SaveSentLabelId is { } saveTo ? [saveTo] : null), ct, attachmentStatus: scan.Statuses);
            // Recipients go to "Other contacts" once per send (inside the Sent-copy step, so a retried dispatch does not count twice).
            await sp.GetRequiredService<Contacts.ContactRecorder>().RecordSentAsync(o.TenantId, o.UserId,
                state.AllRecipients.Select(r => new MailboxAddress(r.Name, r.Address.Trim())), ct);
            if (o.ArchiveThread && state.ReplyToMessageId is { } replied)
            {
                var threads = await store.GetMessagesThreadsAsync(access, [replied], ct);
                await store.ApplyAsync(access, await store.ResolveMessagesAsync(access, threads, [], ct), new MessageChange { RemoveSystem = [SystemLabels.Inbox] }, ct);
            }

            // \Answered / $Forwarded go through the store: new modseq + change log, so IMAP clients see them.
            if (state.ReplyToMessageId is { } replyTo && state.Mode is "reply" or "replyAll" or "forward")
            {
                await store.MarkRepliedAsync(access, replyTo, forwarded: state.Mode == "forward", ct);
            }
        }

        var archive = routingActions.Where(a => a.Type == "BCC" && a.Address is not null).Select(a => a.Address!).ToList();

        // 2. Recipients: ours are delivered directly (PROMPT 2.2 step 3), the rest go to the outbound queue.
        var resolver = sp.GetRequiredService<RecipientResolver>();
        var external = new List<string>();
        var ownCopy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // outside address -> the person in Bcc whose encrypted copy it gets
        var failed = new List<DsnRecipient>();
        var delivered = new List<DsnRecipient>();
        Exception? stuck = null; // a mailbox that failed keeps nobody else from their copy (BUG-503)
        MimeMessage? parsedForRecipients = null;
        foreach (var rcpt in state.AllRecipients.Select(r => r.Address.Trim()).Concat(archive).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var hidden = smime?.Hidden.ContainsKey(rcpt) == true;
            var message = hidden ? SecureMail.SmimeSending.Apply(smime!, plain, rcpt) : forRecipients; // BUG-579
            var r = await FitsAlreadyAsync(db, await resolver.ResolveAsync(rcpt, message.Length, ct), rfcId, own: o.MailboxId, ct);
            switch (r.Status)
            {
                case RecipientStatus.NotOurDomain:
                    AddExternal([rcpt]);
                    break;
                case RecipientStatus.Ok when r.GroupId is { } gid
                                              && await sp.GetRequiredService<Admin.Directory.GroupPosting>().CheckAsync(r.TenantId, gid, o.FromAddress, ct) is var posting
                                              && posting != Admin.Directory.PostingDecision.Allow:
                    // A group's posting rules hold for mail from inside too (BUG-190): refused, or held for its moderator.
                    if (posting == Admin.Directory.PostingDecision.Refuse)
                    {
                        const string refused = "550 5.7.1 You are not allowed to post to this group";
                        failed.Add(new DsnRecipient(rcpt, DsnAction.Failed, "5.7.1", settings.MailHostname, refused, DateTimeOffset.UtcNow));
                        await LogAsync(db, o, rcpt, message.Length, MailDirection.Internal, MailLogStatus.Bounced, refused, ct);
                    }
                    else
                    {
                        var outside = Waiting(rcpt, r.ExternalMembers);
                        if (await HeldBeforeAsync(db, o, rfcId, rcpt, ct))
                        {
                            break;
                        }

                        await sp.GetRequiredService<Admin.Directory.GroupPosting>().HoldAsync(r.TenantId, message, o.FromAddress, o.FromAddress, state.Subject,
                            r.MailboxIds.ToList(), ct, outside: outside,
                            logRow: LogRow(o.TenantId, o.RfcMessageId, o.FromAddress, rcpt, message.Length, MailDirection.Internal, MailLogStatus.Quarantined, "250 2.0.0 held for the group's moderator"));
                    }

                    break;
                case RecipientStatus.Ok:
                    // Another organisation here applies its own inbound policies (BUG-262).
                    var verdict = await sp.GetRequiredService<OtherTenantInbound>().CheckAsync(o.TenantId, r,
                        parsedForRecipients ??= MimeMessage.Parse(new MemoryStream(forRecipients, writable: false)), new MemoryStream(forRecipients, writable: false), ct);
                    if (verdict.Refusal is { } refusal)
                    {
                        failed.Add(new DsnRecipient(rcpt, DsnAction.Failed, refusal[4..9], settings.MailHostname, refusal, DateTimeOffset.UtcNow));
                        await LogAsync(db, o, rcpt, message.Length, MailDirection.Internal, MailLogStatus.Bounced, refusal, ct);
                        break;
                    }

                    AddExternal(verdict.ExternalCopies);
                    if (verdict.Quarantine)
                    {
                        var outside = Waiting(rcpt, verdict.OutsideMembers);
                        if (await HeldBeforeAsync(db, o, rfcId, rcpt, ct))
                        {
                            break;
                        }

                        await sp.GetRequiredService<Admin.Directory.GroupPosting>().HoldAsync(r.TenantId, message, o.FromAddress, o.FromAddress, state.Subject,
                            verdict.Mailboxes.ToList(), ct, reason: OtherTenantInbound.RoutingReason, outside: outside,
                            logRow: LogRow(o.TenantId, o.RfcMessageId, o.FromAddress, rcpt, message.Length, MailDirection.Internal, MailLogStatus.Quarantined, "250 2.0.0 held by the recipient's organisation"));
                        break;
                    }

                    AddExternal(verdict.OutsideMembers);
                    var missed = false;
                    foreach (var mb in verdict.Mailboxes)
                    {
                        try
                        {
                            // Mail to myself: my mailbox already holds the Sent copy with this Message-ID; the inbox copy is a
                            // second message (Outlook: one in Sent Items, one in the Inbox), so two copies mean "delivered" (BUG-120).
                            if (await CountMessagesAsync(db, r.TenantId, mb, rfcId, ct) < (mb == o.MailboxId ? 2 : 1))
                            {
                                // Internal mail goes through the recipient's rules too: blocks, filters, forwarding, vacation (PROMPT 6.8).
                                var rules = sp.GetRequiredService<Rules.MailboxRules>();
                                var s = new MemoryStream(message, writable: false);
                                var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
                                var incoming = new Rules.IncomingMessage(facts, message, o.FromAddress, DateTimeOffset.UtcNow, IsSpam: false, SpamIsFinal: false);
                                var plan = await rules.PlanAsync(r.TenantId, mb, [rcpt], incoming, ct);
                                s.Position = 0;
                                var stored = await store.DeliverAsync(new DeliveryRequest(r.TenantId, s, facts, [plan.Delivery], incoming.ReceivedAt, AttachmentStatus: scan.Statuses), ct);
                                await rules.AfterDeliveryAsync(r.TenantId, mb, plan, incoming, stored[0].ThreadId, stored[0].MessageId);
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                        {
                            log.LogError(ex, "Send {Id}: mailbox {Mailbox} did not take the message", o.Id, mb);
                            db.ChangeTracker.Clear();
                            missed = true;
                            stuck ??= o.Attempts < MaxMailboxAttempts ? ex : null;
                        }
                    }

                    if (missed)
                    {
                        if (o.Attempts >= MaxMailboxAttempts)
                        {
                            const string problem = "451 4.3.0 The mailbox could not take the message";
                            failed.Add(new DsnRecipient(rcpt, DsnAction.Failed, "4.3.0", settings.MailHostname, problem, DateTimeOffset.UtcNow));
                            await LogAsync(db, o, rcpt, message.Length, MailDirection.Internal, MailLogStatus.Bounced, problem, ct);
                        }

                        break;
                    }

                    await LogAsync(db, o, rcpt, message.Length, MailDirection.Internal, MailLogStatus.Delivered, "250 2.0.0 delivered internally", ct);
                    delivered.Add(new DsnRecipient(rcpt, DsnAction.Delivered, "2.0.0", settings.MailHostname, "250 2.0.0 delivered to the mailbox", DateTimeOffset.UtcNow));
                    break;
                case RecipientStatus.NotYetProvisioned when o.Attempts < MaxMailboxAttempts:
                    // BlueID cannot say now whether the address exists, or the person has no mailbox yet: tried again, as the MX asks of others.
                    stuck ??= new InvalidOperationException("The mailbox of a recipient is not ready");
                    break;
                default:
                    var (status, text) = RefusalOf(r.Status);
                    failed.Add(new DsnRecipient(rcpt, DsnAction.Failed, status, settings.MailHostname, text, DateTimeOffset.UtcNow));
                    await LogAsync(db, o, rcpt, message.Length, MailDirection.Internal, MailLogStatus.Bounced, text, ct);
                    break;
            }

            void AddExternal(IEnumerable<string> addresses)
            {
                foreach (var a in addresses.Where(a => !external.Contains(a, StringComparer.OrdinalIgnoreCase)))
                {
                    external.Add(a);
                    if (hidden)
                    {
                        ownCopy[a] = rcpt;
                    }
                }
            }
        }

        // A confidential message leaves only as a link, which nobody sends later for one that waits: its writer is told (BUG-554).
        IReadOnlyList<string> Waiting(string group, IReadOnlyList<string>? members)
        {
            if (state.Confidential is null || members is not { Count: > 0 })
            {
                return members ?? [];
            }

            failed.Add(new DsnRecipient(group, DsnAction.Failed, "5.7.1", settings.MailHostname,
                "550 5.7.1 A confidential message that waits for approval does not go to the group's outside members", DateTimeOffset.UtcNow));
            return [];
        }

        // 3. Outbound queue: DKIM-signed with the From domain's key, one row per external recipient, once per send.
        if (external.Count > 0 && state.Confidential is { } confidential)
        {
            // Confidential mode: outside recipients get a personal link to the message instead of the message.
            var senderName = await db.Users.IgnoreQueryFilters().Where(u => u.Id == o.UserId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
            await sp.GetRequiredService<ConfidentialService>().SendLinksAsync(o, confidential, state.Subject, forRecipients, external, senderName,
                await LocaleAsync(db, o.UserId, ct), ct);
        }
        else if (external.Count > 0)
        {
            // Mandatory footer for mail leaving the organisation (policy outbound_footer, PROMPT 7.4); internal copies stay as written.
            var footer = await policies.TextAsync(o.TenantId, await policies.OrgUnitOfAsync(o.UserId, ct), BlueMail.Application.Features.Admin.Policies.PolicyKeys.OutboundFooter, ct);
            var withFooter = !string.IsNullOrWhiteSpace(footer);
            var plainExternal = !withFooter
                ? plain
                : await composer.BuildAsync(access, state with { From = o.FromAddress, Html = state.Html + "<hr><p>" + System.Net.WebUtility.HtmlEncode(footer).Replace("\n", "<br>", StringComparison.Ordinal) + "</p>" },
                    rfcId, date, includeBcc: false, makeLinks: true, ct);
            foreach (var group in external.GroupBy(a => ownCopy.GetValueOrDefault(a, ""), StringComparer.OrdinalIgnoreCase))
            {
                var copyId = group.Key.Length == 0 ? o.Id : OwnCopyId(o.Id, group.Key);
                if (await db.OutboundMessages.IgnoreQueryFilters().AnyAsync(m => m.OutgoingId == copyId, ct))
                {
                    continue;
                }

                // The footer goes under the signature and the encryption: the copy built again for it left without both (BUG-580).
                var message = smime is null ? plainExternal
                    : group.Key.Length > 0 ? SecureMail.SmimeSending.Apply(smime, plainExternal, group.Key)
                    : withFooter ? SecureMail.SmimeSending.Apply(smime, plainExternal) : forRecipients;
                var signed = await SignAsync(sp, o.TenantId, o.FromAddress, message, ct);
                await QueueAsync(sp, o.TenantId, copyId, o.UserId, o.FromAddress, o.RfcMessageId, signed, [.. group], ct, notifySuccess: state.DeliveryReceipt);
            }
        }

        if (stuck is not null)
        {
            throw new InvalidOperationException("A mailbox did not take the message; the send is tried again", stuck);
        }

        if (failed.Count > 0 && !await HasDsnAsync(db, o, ct))
        {
            var subject = state.Subject;
            var dsn = DsnBuilder.Build(settings.MailHostname, o.FromAddress, await LocaleAsync(db, o.UserId, ct), subject, rfcId, DsnBuilder.HeadersOf(forRecipients), failed,
                o.SendAt, DsnMessageId(o), DateTimeOffset.UtcNow);
            await DeliverRawAsync(store, o.TenantId, dsn, new MailboxDelivery(o.MailboxId, [SystemLabels.Inbox, SystemLabels.CategoryUpdates]), ct);
        }

        // Outlook "Request a delivery receipt": our own recipients are reported at once (the Internet ones by their servers).
        if (state.DeliveryReceipt && delivered.Count > 0 && !await HasMessageAsync(db, o.TenantId, o.MailboxId, DeliveredDsnMessageId(o), ct))
        {
            var dsn = DsnBuilder.Build(settings.MailHostname, o.FromAddress, await LocaleAsync(db, o.UserId, ct), state.Subject, rfcId, DsnBuilder.HeadersOf(forRecipients),
                delivered, o.SendAt, DeliveredDsnMessageId(o), DateTimeOffset.UtcNow);
            await DeliverRawAsync(store, o.TenantId, dsn, new MailboxDelivery(o.MailboxId, [SystemLabels.Inbox, SystemLabels.CategoryUpdates]), ct);
        }

        // Sent with a shared mailbox's address from another mailbox: a copy for its other members, when its administrator wants one.
        try
        {
            await SharedSentCopies.StoreAsync(db, store, access, o.FromAddress, rfcId, forSent, scan.Statuses, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Send {Id}: the shared mailbox {From} did not take its Sent copy", o.Id, o.FromAddress);
            db.ChangeTracker.Clear();
            if (o.Attempts < MaxMailboxAttempts)
            {
                throw; // every step before this one is done once only: the next try comes back to this copy
            }
        }

        // 4. The draft is done: its stored versions leave the Drafts/Scheduled labels.
        if (draft.MessageId is { } dm)
        {
            await store.ApplyAsync(access, [dm], new MessageChange { Expunge = true }, ct);
        }

        await db.Drafts.IgnoreQueryFilters().Where(d => d.Id == draft.Id).ExecuteUpdateAsync(d => d.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
    }

    /// <summary>What <c>outbound_messages.outgoing_id</c> (queued once) holds for the copy of one person in Bcc: always the same for one send.</summary>
    private static Guid OwnCopyId(Guid outgoing, string address) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(outgoing.ToString("N") + ":" + address.ToLowerInvariant())).AsSpan(0, 16));

    private string DsnMessageId(Outgoing o) => $"dsn-{o.Id:N}@{settings.MailHostname}";

    private string DeliveredDsnMessageId(Outgoing o) => $"dsn-ok-{o.Id:N}@{settings.MailHostname}";

    /// <summary>
    /// An earlier try of this send already holds it for this recipient. Each try builds the message again with another Date and other
    /// boundaries, so <c>HoldAsync</c> did not know it and the moderator got one more copy per try.
    /// </summary>
    private static Task<bool> HeldBeforeAsync(BlueMailDbContext db, Outgoing o, string rfcId, string rcpt, CancellationToken ct) =>
        LoggedBeforeAsync(db, o, rfcId, rcpt, MailDirection.Internal, MailLogStatus.Quarantined, ct);

    private static Task<bool> LoggedBeforeAsync(BlueMailDbContext db, Outgoing o, string rfcId, string rcpt, MailDirection dir, MailLogStatus status, CancellationToken ct) =>
        db.MailLog.IgnoreQueryFilters().AnyAsync(l => l.TenantId == o.TenantId && l.RfcMessageId == rfcId && l.Rcpt == rcpt && l.Direction == dir && l.Status == status, ct);

    private Task<bool> HasDsnAsync(BlueMailDbContext db, Outgoing o, CancellationToken ct) => HasMessageAsync(db, o.TenantId, o.MailboxId, DsnMessageId(o), ct);

    public static Task<bool> HasMessageAsync(BlueMailDbContext db, Guid tenant, Guid mailbox, string rfcId, CancellationToken ct) =>
        db.Messages.IgnoreQueryFilters().AnyAsync(m => m.TenantId == tenant && m.MailboxId == mailbox && m.RfcMessageId == rfcId && m.ExpungedAt == null && m.DeletedAt == null, ct);

    private static Task<int> CountMessagesAsync(BlueMailDbContext db, Guid tenant, Guid mailbox, string rfcId, CancellationToken ct) =>
        db.Messages.IgnoreQueryFilters().CountAsync(m => m.TenantId == tenant && m.MailboxId == mailbox && m.RfcMessageId == rfcId && m.ExpungedAt == null && m.DeletedAt == null, ct);

    /// <summary>What the sender is told about one of our recipients that cannot get the message.</summary>
    internal static (string Status, string Text) RefusalOf(RecipientStatus status) => status switch
    {
        RecipientStatus.OverQuota => ("5.2.2", "552 5.2.2 Mailbox full"),
        RecipientStatus.NotYetProvisioned => ("4.2.1", "450 4.2.1 Mailbox not ready"),
        RecipientStatus.TenantSuspended or RecipientStatus.MailboxDisabled => ("5.2.1", "550 5.2.1 Mailbox disabled"),
        _ => ("5.1.1", "550 5.1.1 No such user here"),
    };

    /// <summary>
    /// A try after a failure: a mailbox that took the message on an earlier one has no room for a second, and its owner was reported
    /// to the sender as "Mailbox full". (<paramref name="own"/>: the sender's mailbox, where one copy is the Sent copy.)
    /// </summary>
    internal static async Task<ResolvedRecipient> FitsAlreadyAsync(BlueMailDbContext db, ResolvedRecipient r, string rfcId, Guid own, CancellationToken ct) =>
        r.Status == RecipientStatus.OverQuota && await CountMessagesAsync(db, r.TenantId, r.MailboxIds[0], rfcId, ct) >= (r.MailboxIds[0] == own ? 2 : 1)
            ? r with { Status = RecipientStatus.Ok }
            : r;

    /// <returns>The id of the stored message.</returns>
    public static async Task<Guid> DeliverRawAsync(PgMailStore store, Guid tenant, byte[] raw, MailboxDelivery target, CancellationToken ct,
        string? authResultsJson = null, IReadOnlyDictionary<string, VirusStatus>? attachmentStatus = null)
    {
        var s = new MemoryStream(raw, writable: false);
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        s.Position = 0;
        return (await store.DeliverAsync(new DeliveryRequest(tenant, s, facts, [target], DateTimeOffset.UtcNow, authResultsJson, AttachmentStatus: attachmentStatus), ct))[0].MessageId;
    }

    private static async Task<string?> LocaleAsync(BlueMailDbContext db, Guid user, CancellationToken ct) =>
        await db.Users.IgnoreQueryFilters().Where(u => u.Id == user).Select(u => u.Locale ?? db.Tenants.IgnoreQueryFilters().Where(t => t.Id == u.TenantId).Select(t => t.DefaultLocale).First()).FirstOrDefaultAsync(ct);

    internal static async Task<byte[]> SignAsync(IServiceProvider sp, Guid tenant, string from, byte[] message, CancellationToken ct)
    {
        var domain = from[(from.LastIndexOf('@') + 1)..].ToLowerInvariant();
        var key = await sp.GetRequiredService<DkimKeyService>().SigningKeyAsync(tenant, domain, ct);
        if (key is null)
        {
            return message; // not a domain of the tenant (cannot happen for permitted From addresses)
        }

        using (key.Rsa)
        {
            var header = new DkimSigner(key.Domain, key.Selector, key.Rsa).Sign(new MemoryStream(message, writable: false));
            return [.. header, .. message];
        }
    }

    /// <summary>Signed message into the outbound queue, one row per external recipient (outgoingId null: SMTP submission).</summary>
    internal static async Task QueueAsync(IServiceProvider sp, Guid tenant, Guid? outgoingId, Guid userId, string from, string rfcMessageId, byte[] signed,
        List<string> rcpts, CancellationToken ct, bool notifySuccess = false)
    {
        var db = sp.GetRequiredService<BlueMailDbContext>();
        var blobs = sp.GetRequiredService<BlobStore>();
        var stream = new MemoryStream(signed, writable: false);
        var sha = await BlobStore.HashAsync(stream, ct);
        await BlobRefs.EnsureAsync(db, blobs, tenant, sha, stream, ct);

        var msgId = Guid.NewGuid();
        var smtpUtf8 = !System.Text.Ascii.IsValid(from) || rcpts.Any(r => !System.Text.Ascii.IsValid(r));
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.outbound_messages (id, tenant_id, outgoing_id, sender_user_id, blob_sha256, size, envelope_from, dkim_domain, rfc_message_id,
                smtp_utf8, eight_bit, priority, is_notification, sender_locale, notify_success, created_at)
            VALUES ({msgId}, {tenant}, {outgoingId}, {userId}, {sha}, {signed.LongLength}, {from}, {from[(from.LastIndexOf('@') + 1)..]},
                {rfcMessageId.Trim('<', '>')}, {smtpUtf8}, {true}, {0}, {false}, {await LocaleAsync(db, userId, ct)}, {notifySuccess}, now())
            ON CONFLICT (outgoing_id) WHERE outgoing_id IS NOT NULL DO NOTHING
            """, ct);
        if (inserted == 1)
        {
            foreach (var r in rcpts)
            {
                var domain = r[(r.LastIndexOf('@') + 1)..].ToLowerInvariant();
                var suppressed = await db.Suppressions.AnyAsync(s => (s.TenantId == null || s.TenantId == tenant) && s.Address == r.ToLowerInvariant()
                                                                     && (s.ExpiresAt == null || s.ExpiresAt > DateTimeOffset.UtcNow), ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO mta.outbound_recipients (tenant_id, outbound_message_id, rcpt, domain, status, attempts, next_attempt_at)
                    VALUES ({tenant}, {msgId}, {r}, {domain}, {(suppressed ? "SUPPRESSED" : "QUEUED")}, {0}, now())
                    """, ct);
                await LogAsync(db, tenant, rfcMessageId, from, r, signed.Length, MailDirection.Outbound, suppressed ? MailLogStatus.Rejected : MailLogStatus.Queued,
                    suppressed ? "suppressed (earlier hard bounce or complaint)" : "queued", ct);
            }
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>What became of one recipient of a send, said once: every further try for the others said it again.</summary>
    private static async Task LogAsync(BlueMailDbContext db, Outgoing o, string rcpt, long size, MailDirection dir, MailLogStatus status, string response, CancellationToken ct)
    {
        if (!await LoggedBeforeAsync(db, o, o.RfcMessageId.Trim('<', '>'), rcpt, dir, status, ct))
        {
            await LogAsync(db, o.TenantId, o.RfcMessageId, o.FromAddress, rcpt, size, dir, status, response, ct);
        }
    }

    internal static async Task LogAsync(BlueMailDbContext db, Guid tenant, string rfcMessageId, string from, string rcpt, long size, MailDirection dir, MailLogStatus status,
        string response, CancellationToken ct)
    {
        db.MailLog.Add(LogRow(tenant, rfcMessageId, from, rcpt, size, dir, status, response));
        await db.SaveChangesAsync(ct);
    }

    private static MailLogEntry LogRow(Guid tenant, string rfcMessageId, string from, string rcpt, long size, MailDirection dir, MailLogStatus status, string response) => new()
    {
        TenantId = tenant, Direction = dir, RfcMessageId = rfcMessageId.Trim('<', '>'), EnvelopeFrom = from, Rcpt = rcpt, Size = size,
        Status = status, SmtpResponse = response, OccurredAt = DateTimeOffset.UtcNow,
    };
}
