using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Rules;

/// <summary>
/// Outlook "Delete invitations and responses that have been updated". Every meeting mail delivered to a user's mailbox is
/// recorded (UID, iTIP method, sequence, who answered); when the user has the option on, a newer invitation or
/// cancellation moves the older invitations of the meeting to Trash, and a newer answer from a guest moves that guest's
/// older answers there. Mail about one occurrence (RECURRENCE-ID) is left alone: it does not replace the series' mail.
/// </summary>
public sealed class InviteTracker(BlueMailDbContext db, PgMailStore store)
{
    private static readonly string[] Invitations = ["REQUEST", "CANCEL"];
    private static readonly string[] Answers = ["REPLY", "COUNTER"];

    /// <param name="sender">The From address of the mail, null when DMARC failed.</param>
    public async Task TrackAsync(MailboxAccess access, Guid messageId, Calendar.CalendarEvent e, string? sender, CancellationToken ct)
    {
        var method = e.Method.ToUpperInvariant();
        if ((!Invitations.Contains(method) && !Answers.Contains(method)) || e.RecurrenceAt is not null || e.RecurrenceId is not null)
        {
            return;
        }

        var attendee = Answers.Contains(method) ? e.Attendees.FirstOrDefault()?.Address.Trim().ToLowerInvariant() ?? "" : "";
        if (attendee.Length > 320)
        {
            return;
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mail.invite_messages (id, tenant_id, mailbox_id, message_id, uid, method, sequence, attendee, received_at)
            VALUES ({Guid.NewGuid()}, {access.TenantId}, {access.MailboxId}, {messageId}, {e.Uid}, {method}, {e.Sequence}, {attendee}, now())
            ON CONFLICT (message_id) DO NOTHING
            """, ct);

        var json = await db.UserSettings.IgnoreQueryFilters().AsNoTracking().Where(s => s.UserId == access.ActorUserId).Select(s => s.Settings).FirstOrDefaultAsync(ct);
        if (!Me.MailSettings.Parse(json).DeleteUpdatedInvitations)
        {
            return;
        }

        // Only the organizer replaces invitations and only the guest replaces their answer, and only mail from that same
        // address is moved: another guest knows the UID too and must not clear the real invitation away (BUG-184).
        var from = sender?.Trim().ToLowerInvariant() ?? "";
        var entitled = Invitations.Contains(method) ? e.Organizer?.Address.Trim().ToLowerInvariant() : attendee;
        if (from.Length == 0 || from != entitled)
        {
            return;
        }

        var older = db.InviteMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.MailboxId == access.MailboxId && x.Uid == e.Uid && x.MessageId != messageId && x.Sequence <= e.Sequence
                        && db.Messages.IgnoreQueryFilters().Any(m => m.Id == x.MessageId && m.MailboxId == access.MailboxId && m.FromAddr!.ToLower() == from));
        older = Invitations.Contains(method)
            ? older.Where(x => Invitations.Contains(x.Method))
            : older.Where(x => Answers.Contains(x.Method) && x.Attendee == attendee);
        var ids = await older.Select(x => x.MessageId).ToListAsync(ct);
        if (ids.Count > 0)
        {
            await store.ApplyAsync(access, ids, new MessageChange { AddSystem = [SystemLabels.Trash], RemoveSystem = [SystemLabels.Inbox, SystemLabels.Spam] }, ct);
        }
    }
}
