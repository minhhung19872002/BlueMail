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

        if (await InSentAsync(db, store, access.TenantId, mailbox, rfcId, ct))
        {
            return;
        }

        await OutgoingDispatcher.DeliverRawAsync(store, access.TenantId, message, new MailboxDelivery(mailbox, [SystemLabels.Sent], Seen: true), ct,
            attachmentStatus: attachmentStatus);
    }

    /// <summary>A message with this Message-ID is under Sent; one in another folder (a draft, a copy that came in) is not the Sent copy.</summary>
    internal static async Task<bool> InSentAsync(BlueMailDbContext db, PgMailStore store, Guid tenant, Guid mailbox, string rfcId, CancellationToken ct)
    {
        var same = await WithIdAsync(db, tenant, mailbox, rfcId, ct);
        return same.Count > 0 && (await store.InSystemLabelsAsync(PgMailStore.SystemAccess(tenant, mailbox), same, [SystemLabels.Sent], ct)).Count > 0;
    }

    /// <summary>One that came in: neither the Sent copy nor a draft.</summary>
    internal static async Task<bool> CameInAsync(BlueMailDbContext db, PgMailStore store, Guid tenant, Guid mailbox, string rfcId, CancellationToken ct)
    {
        var same = await WithIdAsync(db, tenant, mailbox, rfcId, ct);
        return same.Except(await store.InSystemLabelsAsync(PgMailStore.SystemAccess(tenant, mailbox), same, [SystemLabels.Sent, SystemLabels.Drafts], ct)).Any();
    }

    private static Task<List<Guid>> WithIdAsync(BlueMailDbContext db, Guid tenant, Guid mailbox, string rfcId, CancellationToken ct) =>
        db.Messages.IgnoreQueryFilters()
            .Where(m => m.TenantId == tenant && m.MailboxId == mailbox && m.RfcMessageId == rfcId && m.ExpungedAt == null && m.DeletedAt == null)
            .Select(m => m.Id).ToListAsync(ct);
}
