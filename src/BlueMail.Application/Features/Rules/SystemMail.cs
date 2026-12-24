using Microsoft.Extensions.DependencyInjection;
using BlueMail.Application.Features.Sending;
using BlueMail.Dkim;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Rules;

/// <summary>
/// Mail BlueMail itself sends on a user's behalf (forwards, auto replies, verification codes): internal recipients
/// are delivered directly, external ones go to the outbound queue (BlueMail.Outbound delivers, retries, bounces).
/// </summary>
public sealed class SystemMail(BlueMailDbContext db, PgMailStore store, BlobStore blobs, RecipientResolver resolver, DkimKeyService dkim, IServiceProvider services,
    ILogger<SystemMail> log)
{
    /// <summary>Adds a DKIM signature of <paramref name="domain"/> when the tenant has a key for it.</summary>
    public async Task<byte[]> SignAsync(Guid tenant, string domain, byte[] message, CancellationToken ct)
    {
        var key = await dkim.SigningKeyAsync(tenant, domain.ToLowerInvariant(), ct);
        if (key is null)
        {
            return message;
        }

        using (key.Rsa)
        {
            return [.. new DkimSigner(key.Domain, key.Selector, key.Rsa).Sign(new MemoryStream(message, writable: false)), .. message];
        }
    }

    /// <summary>ARC set (RFC 8617) of <paramref name="domain"/> over a message we pass on, recording what we verified.</summary>
    public async Task<byte[]> ArcSealAsync(Guid tenant, string domain, byte[] message, string authServId, string authResults, ArcStatus chain, CancellationToken ct)
    {
        var key = await dkim.SigningKeyAsync(tenant, domain.ToLowerInvariant(), ct);
        if (key is null || chain == ArcStatus.Fail)
        {
            return message; // a broken chain is not extended (RFC 8617 5.1.2)
        }

        using (key.Rsa)
        {
            return [.. new ArcSigner(key.Domain, key.Selector, key.Rsa).Sign(new MemoryStream(message, writable: false), authServId, authResults, chain), .. message];
        }
    }

    /// <summary>
    /// Sends <paramref name="message"/> to <paramref name="rcpt"/>. <paramref name="envelopeFrom"/> empty = null sender
    /// (no bounce comes back). Returns false when the recipient is internal but cannot receive.
    /// </summary>
    /// <param name="authResultsJson">For a message from outside passed on inside (a forward): what the MX found, so the copy does
    /// not pass for mail from inside (BUG-209). Null for mail the system or a user here writes.</param>
    /// <param name="postedBy">Who posts it when that is not the envelope sender: the person whose rule forwards it (the envelope is
    /// rewritten, and the From of a forwarded message is a stranger's to choose).</param>
    public async Task<bool> SendAsync(Guid tenant, Guid? senderUserId, string envelopeFrom, string rcpt, byte[] message, bool notification, string? locale,
        string? rfcMessageId, CancellationToken ct, string? authResultsJson = null, string? postedBy = null)
    {
        // What people send by an invitation, an answer or a forward meets the organisation's outbound rules like mail they write
        // (BUG-559). The system's own mail and the copies the MX passes on for the organisation do not.
        if (!notification && (senderUserId is not null || postedBy is not null))
        {
            var parsed = BlueMail.Mime.MimeMessage.Parse(new MemoryStream(message, writable: false));
            var actions = await services.GetRequiredService<Admin.Policies.RoutingEngine>().EvaluateAsync(tenant, BlueMail.Domain.Tenants.RoutingDirection.Outbound,
                new Admin.Policies.RoutedMessage(postedBy ?? envelopeFrom, [rcpt], parsed.Subject, parsed.HasFiles(new MemoryStream(message, writable: false))), ct);
            if (actions.Any(a => a.Type == "REJECT"))
            {
                await OutgoingDispatcher.LogAsync(db, tenant, rfcMessageId ?? parsed.MessageId ?? "", postedBy ?? envelopeFrom, rcpt, message.LongLength, MailDirection.Outbound,
                    MailLogStatus.Rejected, "550 5.7.1 Blocked by the organisation's policy", ct);
                return false;
            }
        }

        return await SendAsync(tenant, senderUserId, envelopeFrom, rcpt, message, notification, locale, rfcMessageId, authResultsJson, postedBy, passOn: true, ct);
    }

    /// <param name="passOn">Whether a group's outside members get it too: not for a group that is itself an outside member of another
    /// organisation's group, or two such groups would send to each other without end.</param>
    private async Task<bool> SendAsync(Guid tenant, Guid? senderUserId, string envelopeFrom, string rcpt, byte[] message, bool notification, string? locale,
        string? rfcMessageId, string? authResultsJson, string? postedBy, bool passOn, CancellationToken ct)
    {
        var r = await resolver.ResolveAsync(rcpt, message.Length, ct);
        if (r.Status == RecipientStatus.Ok)
        {
            // People's mail to colleagues counts as the mail they write on the web does (every recipient): invitations of an event of
            // 100 colleagues, changed again and again, were delivered past the person's day (BUG-360, as BUG-319 outside).
            if (!notification && await services.GetRequiredService<TenantSendingLimit>().ReserveAsync(tenant, senderUserId, 1, 0, ct) is { } limitedInside)
            {
                log.LogWarning("Mail of tenant {Tenant} to {Rcpt} not delivered: {Limit}", tenant, rcpt, limitedInside);
                throw new Common.AppException(limitedInside, System.Net.HttpStatusCode.TooManyRequests);
            }

            // A forwarded message's files keep their scan (BUG-267).
            var statuses = notification ? null : await Scanning.MessageScan.StatusesAsync(services, message, ct);
            var mailboxes = r.MailboxIds;
            IReadOnlyList<string> outside = [];
            var fromAddress = envelopeFrom;
            if (!notification || postedBy is not null)
            {
                // People's mail meets what the mail they write on the web meets: an invitation reached a group closed to them, another
                // organisation past its inbound rules, and the Inbox of someone who blocked them (BUG-422).
                var parsed = BlueMail.Mime.MimeMessage.Parse(new MemoryStream(message, writable: false));
                fromAddress = parsed.From.FirstOrDefault()?.Address ?? envelopeFrom;
                if (await AdmitAsync(tenant, r, rcpt, postedBy ?? envelopeFrom, fromAddress, parsed, message, rfcMessageId, authResultsJson, ct) is not { } admitted)
                {
                    return false;
                }

                if (admitted.Held)
                {
                    return true;
                }

                mailboxes = admitted.Mailboxes;
                outside = admitted.OutsideMembers;
                foreach (var copy in admitted.ExternalCopies)
                {
                    await SendAsync(tenant, senderUserId, envelopeFrom, copy, message, notification, locale, rfcMessageId, ct, authResultsJson);
                }
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo? stuck = null; // the other members of a group get theirs first (BUG-504)
            foreach (var mb in mailboxes)
            {
                try
                {
                    var blocked = !notification && await BlockedAsync(r.TenantId, mb, fromAddress, ct);
                    var stored = await OutgoingDispatcher.DeliverRawAsync(store, r.TenantId, message, new MailboxDelivery(mb,
                        blocked ? [SystemLabels.Spam] : [SystemLabels.Inbox, SystemLabels.CategoryPrimary], DeliveredTo: [rcpt]), ct, authResultsJson, statuses);
                    if (!notification && !blocked && System.Text.Encoding.ASCII.GetString(message).Contains("text/calendar", StringComparison.OrdinalIgnoreCase))
                    {
                        // An invitation inside the organisation: a guest who is away may decline it at once (resolved here: it sends mail itself).
                        try
                        {
                            await services.GetRequiredService<AwayDecliner>().CheckAsync(r.TenantId, mb, stored, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                        {
                            log.LogError(ex, "Declining an invitation while away failed for mailbox {Mailbox}", mb); // the invitation is delivered
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogError(ex, "Mail to {Rcpt}: mailbox {Mailbox} did not take the message", rcpt, mb);
                    stuck ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
            }

            // A group's outside members, as the MX does (BUG-554).
            if (outside.Count > 0 && !passOn)
            {
                log.LogWarning("Mail to {Rcpt} does not go to the {Count} outside members of the group: it came through another group", rcpt, outside.Count);
                outside = [];
            }

            foreach (var member in outside)
            {
                try
                {
                    await SendAsync(tenant, senderUserId, envelopeFrom, member, message, notification, locale, rfcMessageId, authResultsJson, postedBy, passOn: false, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogError(ex, "Mail to {Rcpt}: not sent to the outside member {Member}", rcpt, member);
                    stuck ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                }
            }

            stuck?.Throw();
            return true;
        }

        if (r.Status != RecipientStatus.NotOurDomain)
        {
            // The domain is one of ours (BlueID says so) but nobody here takes this address: the message is not sent.
            log.LogWarning("System mail to {Rcpt} not sent: the domain is hosted here and the recipient is {Status}", rcpt, r.Status);
            return false;
        }

        // People's mail sent on their behalf (meeting invitations and answers, forwards, forwarded meetings) counts against the
        // organisation's daily limit like the mail they write: an event of 500 outside guests, changed again and again, sent
        // without end past it (BUG-319). Notifications (bounces, receipts) are the system's own.
        if (!notification && await services.GetRequiredService<TenantSendingLimit>().ReserveAsync(tenant, senderUserId, 1, 0, ct) is { } limited)
        {
            log.LogWarning("Mail of tenant {Tenant} to {Rcpt} not sent: {Limit}", tenant, rcpt, limited);
            throw new Common.AppException(limited, System.Net.HttpStatusCode.TooManyRequests);
        }

        var stream = new MemoryStream(message, writable: false);
        var sha = await BlobStore.HashAsync(stream, ct);
        await BlobRefs.EnsureAsync(db, blobs, tenant, sha, stream, ct);

        var id = Guid.NewGuid();
        var domain = rcpt[(rcpt.LastIndexOf('@') + 1)..].ToLowerInvariant();
        var dkimDomain = envelopeFrom.Contains('@', StringComparison.Ordinal) ? envelopeFrom[(envelopeFrom.LastIndexOf('@') + 1)..] : null;
        var utf8 = !System.Text.Ascii.IsValid(envelopeFrom) || !System.Text.Ascii.IsValid(rcpt);
        var suppressed = await db.Suppressions.AnyAsync(s => (s.TenantId == null || s.TenantId == tenant) && s.Address == rcpt.ToLowerInvariant()
                                                             && (s.ExpiresAt == null || s.ExpiresAt > DateTimeOffset.UtcNow), ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.outbound_messages (id, tenant_id, outgoing_id, sender_user_id, blob_sha256, size, envelope_from, dkim_domain, rfc_message_id,
                smtp_utf8, eight_bit, priority, is_notification, sender_locale, created_at)
            VALUES ({id}, {tenant}, {null}, {senderUserId}, {sha}, {message.LongLength}, {envelopeFrom}, {dkimDomain}, {rfcMessageId?.Trim('<', '>')},
                {utf8}, {true}, {0}, {notification}, {locale}, now())
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.outbound_recipients (tenant_id, outbound_message_id, rcpt, domain, status, attempts, next_attempt_at)
            VALUES ({tenant}, {id}, {rcpt}, {domain}, {(suppressed ? "SUPPRESSED" : "QUEUED")}, {0}, now())
            """, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private sealed record Admitted(IReadOnlyList<Guid> Mailboxes, IReadOnlyList<string> ExternalCopies, IReadOnlyList<string> OutsideMembers, bool Held);

    /// <summary>
    /// The posting rules of a group and the inbound policies of another organisation, as the dispatcher asks them (BUG-190, BUG-262).
    /// Null: refused. The trace of the sender's organisation says what happened.
    /// </summary>
    private async Task<Admitted?> AdmitAsync(Guid tenant, ResolvedRecipient r, string rcpt, string postedBy, string fromAddress, BlueMail.Mime.MimeMessage parsed,
        byte[] message, string? rfcMessageId, string? authResultsJson, CancellationToken ct)
    {
        var posting = services.GetRequiredService<Admin.Directory.GroupPosting>();
        Task Trace(MailLogStatus status, string reply) => OutgoingDispatcher.LogAsync(db, tenant, rfcMessageId ?? parsed.MessageId ?? "", postedBy, rcpt, message.LongLength,
            MailDirection.Internal, status, reply, ct);

        var decision = r.GroupId is { } group ? await posting.CheckAsync(r.TenantId, group, postedBy, ct) : Admin.Directory.PostingDecision.Allow;
        if (decision == Admin.Directory.PostingDecision.Refuse)
        {
            await Trace(MailLogStatus.Bounced, "550 5.7.1 You are not allowed to post to this group");
            return null;
        }

        // Before a moderator sees it: what the organisation refuses is refused.
        var verdict = await services.GetRequiredService<OtherTenantInbound>().CheckAsync(tenant, r, parsed, new MemoryStream(message, writable: false), ct);
        if (verdict.Refusal is { } refusal)
        {
            await Trace(MailLogStatus.Bounced, refusal);
            return null;
        }

        if (verdict.Quarantine || decision == Admin.Directory.PostingDecision.Moderate)
        {
            await posting.HoldAsync(r.TenantId, message, postedBy, fromAddress, parsed.Subject, verdict.Mailboxes.ToList(), ct, authResultsJson,
                verdict.Quarantine ? OtherTenantInbound.RoutingReason : Admin.Directory.GroupPosting.ModerationReason, verdict.OutsideMembers);
            await Trace(MailLogStatus.Quarantined, verdict.Quarantine ? "250 2.0.0 held by the recipient's organisation" : "250 2.0.0 held for the group's moderator");
            return new Admitted([], [], [], Held: true);
        }

        return new Admitted(verdict.Mailboxes, verdict.ExternalCopies, verdict.OutsideMembers, Held: false);
    }

    /// <summary>The mailbox's owner blocked this sender (Spam, as <see cref="MailboxRules.PlanAsync"/> does).</summary>
    private async Task<bool> BlockedAsync(Guid tenant, Guid mailbox, string from, CancellationToken ct)
    {
        var owner = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.Id == mailbox && m.TenantId == tenant && m.OwnerKind == MailboxOwnerKind.User).Select(m => (Guid?)m.OwnerId).FirstOrDefaultAsync(ct);
        return owner is { } user && await services.GetRequiredService<MailboxRules>().IsBlockedAsync(tenant, user, from.ToLowerInvariant(), ct);
    }
}
