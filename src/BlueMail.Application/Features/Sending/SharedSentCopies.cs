using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Sending;

/// <summary>
/// "Copy items sent as / on behalf of this mailbox" (Exchange MessageCopyForSentAsEnabled, MessageCopyForSendOnBehalfEnabled; P-MAIL-21): mail a
/// member sends with a shared mailbox's address from their own mailbox is also kept in the shared mailbox's Sent, so the others see it.
/// </summary>
public static class SharedSentCopies
{
    /// <summary>
    /// Once per message: a try after a failure stores no second copy. Called after the recipients got theirs, since the shared mailbox may
    /// be one of them: its Inbox copy has the same Message-ID, so only one under Sent counts here.
    /// </summary>
    public static async Task StoreAsync(BlueMailDbContext db, PgMailStore store, MailboxAccess access, string from, string rfcId, byte[] message,
        IReadOnlyDictionary<string, VirusStatus>? attachmentStatus, CancellationToken ct)
    {
        var address = from.Trim().ToLowerInvariant();
        var target = await (from s in db.SharedMailboxes.IgnoreQueryFilters()
                            join m in db.SharedMailboxMembers.IgnoreQueryFilters() on s.Id equals m.SharedMailboxId
                            join b in db.Mailboxes.IgnoreQueryFilters() on s.Id equals b.OwnerId
                            where s.TenantId == access.TenantId && s.Email == address && s.DeletedAt == null
                                  && m.UserId == access.ActorUserId && m.DeletedAt == null
                                  && b.OwnerKind == MailboxOwnerKind.Shared && b.DeletedAt == null && b.LockedAt == null
                                  && b.Id != access.MailboxId // sent from the shared mailbox itself: its Sent has it
                                  && (m.CanSendAs ? s.SaveSentAs : s.SaveSentOnBehalf)
                            select (Guid?)b.Id).FirstOrDefaultAsync(ct);
        if (target is not { } mailbox)
        {
            return;
        }

        var same = await db.Messages.IgnoreQueryFilters()
            .Where(m => m.TenantId == access.TenantId && m.MailboxId == mailbox && m.RfcMessageId == rfcId && m.ExpungedAt == null && m.DeletedAt == null)
            .Select(m => m.Id).ToListAsync(ct);
        if (same.Count > 0 && (await store.InSystemLabelsAsync(PgMailStore.SystemAccess(access.TenantId, mailbox), same, [SystemLabels.Sent], ct)).Count > 0)
        {
            return;
        }

        await OutgoingDispatcher.DeliverRawAsync(store, access.TenantId, message, new MailboxDelivery(mailbox, [SystemLabels.Sent], Seen: true), ct,
            attachmentStatus: attachmentStatus);
    }
}
