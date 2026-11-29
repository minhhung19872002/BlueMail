using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Rules;

/// <summary>
/// Outlook "Decline new invitations for events that occur during this period" (automatic replies): a new invitation, not
/// one already answered, whose time starts within the away period gets a "No" sent to the organizer. Runs after delivery,
/// from the mailbox rules (mail from outside) and from system mail (invitations inside the organisation).
/// </summary>
public sealed class AwayDecliner(BlueMailDbContext db, PgMailStore store, Calendar.Invites invites)
{
    public async Task CheckAsync(Guid tenant, Guid mailboxId, Guid messageId, CancellationToken ct)
    {
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == mailboxId, ct);
        if (mailbox.OwnerKind != MailboxOwnerKind.User)
        {
            return;
        }

        var v = await db.Vacations.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.UserId == mailbox.OwnerId && x.TenantId == tenant, ct);
        if (v is not { Enabled: true, DeclineInvitations: true, StartAt: { } from, EndAt: { } until } || DateTimeOffset.UtcNow >= until)
        {
            return;
        }

        var access = await store.OpenAsync(tenant, mailbox.OwnerId, mailboxId, ct);
        if (await invites.LoadAsync(access, messageId, ct) is not { } loaded || loaded.Event.Method != "REQUEST" || loaded.Event.Status == "CANCELLED"
            || loaded.Event.Start >= until || loaded.Event.Start < from)
        {
            return;
        }

        if (await db.InviteResponses.IgnoreQueryFilters().AnyAsync(r => r.MailboxId == mailboxId && r.Uid == loaded.Event.Uid, ct))
        {
            return; // an update of a meeting already answered
        }

        await invites.RespondAsync(access, messageId, loaded.Event, loaded.Mine, "DECLINED", sendReply: true, ct);
    }
}
