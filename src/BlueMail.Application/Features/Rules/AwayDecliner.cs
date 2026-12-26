using Microsoft.Extensions.Logging;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Rules;

/// <summary>
/// Meeting mail just delivered to a user's mailbox. First <see cref="InviteTracker"/> records it (and moves outdated
/// invitations/answers to Trash when the user asked for that), and the calendar takes what it says. Then Outlook "Decline new invitations for events that occur
/// during this period" (automatic replies): a new invitation, not one already answered, whose time starts within the away
/// period gets a "No" sent to the organizer. Runs after delivery, from the mailbox rules (mail from outside) and from
/// system mail (invitations inside the organisation).
/// </summary>
public sealed class AwayDecliner(BlueMailDbContext db, PgMailStore store, Calendar.Invites invites, InviteTracker tracker, Calendar.Calendars calendars,
    ILogger<AwayDecliner> log)
{
    /// <summary>Invitations one mailbox answers (declines while away included) in a day before declining stops (BUG-336).</summary>
    public const int MaxDeclinesPerDay = 100;

    public async Task CheckAsync(Guid tenant, Guid mailboxId, Guid messageId, CancellationToken ct)
    {
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == mailboxId, ct);
        if (mailbox.OwnerKind != MailboxOwnerKind.User)
        {
            return;
        }

        var access = await store.OpenAsync(tenant, mailbox.OwnerId, mailboxId, ct);
        (Calendar.CalendarEvent Event, HashSet<string> Mine, string? Sender)? loaded;
        try
        {
            loaded = await invites.LoadAsync(access, messageId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Delivery is done; a meeting mail that cannot be read only misses this housekeeping.
            log.LogError(ex, "Reading the meeting mail {Message} of mailbox {Mailbox} after delivery failed", messageId, mailboxId);
            return;
        }

        if (loaded is not { } meeting)
        {
            return;
        }

        try
        {
            await tracker.TrackAsync(access, messageId, meeting.Event, meeting.Sender, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Only the tidying up of older meeting mail: the calendar still takes what this one says.
            db.ChangeTracker.Clear();
            log.LogError(ex, "Recording the meeting mail {Message} of mailbox {Mailbox} failed", messageId, mailboxId);
        }

        try
        {
            // As Outlook: a guest's answer, a new time or a cancellation is in the calendar when it arrives. It waited until the mail was
            // opened, and people were reminded of, and went to, meetings that had been moved or cancelled (BUG-731).
            await invites.ApplyToCalendarAsync(access, meeting.Event, meeting.Sender, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            log.LogError(ex, "Bringing the calendar up to date from {Message} of mailbox {Mailbox} failed", messageId, mailboxId);
        }

        var v = await db.Vacations.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.UserId == mailbox.OwnerId && x.TenantId == tenant, ct);
        if (await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == mailbox.OwnerId && u.Status != BlueMail.Domain.Identity.UserStatus.Active, ct))
        {
            return; // turned off at BlueID: no automatic answers in their name (docs/00 D41)
        }

        if (meeting.Event.Method == "REFRESH")
        {
            try
            {
                await calendars.AnswerRefreshAsync(tenant, mailbox.OwnerId, meeting.Event, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "Answering the meeting refresh {Message} of mailbox {Mailbox} failed", messageId, mailboxId);
            }

            return;
        }

        if (v is not { Enabled: true, DeclineInvitations: true, StartAt: { } from, EndAt: { } until } || DateTimeOffset.UtcNow >= until)
        {
            return;
        }

        if (meeting.Event.AllDay)
        {
            // An all-day event is kept as its date at midnight UTC: compared with the period as the person's calendar and clock show it.
            var zone = await invites.ReaderZoneAsync(access, null, ct);
            from = new DateTimeOffset(TimeZoneInfo.ConvertTime(from, zone).DateTime, TimeSpan.Zero);
            until = new DateTimeOffset(TimeZoneInfo.ConvertTime(until, zone).DateTime, TimeSpan.Zero);
        }

        if (meeting.Event.Method != "REQUEST" || meeting.Event.Status == "CANCELLED" || meeting.Event.Start >= until || meeting.Event.Start < from)
        {
            return;
        }

        if (GoesOnAfter(meeting.Event, until))
        {
            return; // a week away said No to a whole year of meetings (BUG-724): the person answers
        }

        if (meeting.Sender is null || !meeting.Sender.Equals(meeting.Event.Organizer?.Address, StringComparison.OrdinalIgnoreCase))
        {
            return; // the answer goes to the organizer: never to an address the sender only named (BUG-184)
        }

        var answerUid = Calendar.Invites.AnswerUid(meeting.Event);
        if (await db.InviteResponses.IgnoreQueryFilters().AnyAsync(r => r.MailboxId == mailboxId && (r.Uid == meeting.Event.Uid || r.Uid == answerUid), ct))
        {
            return; // an update of a meeting already answered
        }

        // Counted and answered under the mailbox's lock (a session lock: the answer runs transactions of its own): invitations
        // delivered at once all saw a decline left (BUG-393).
        object[] key = ["bluemail.away-declines:" + mailboxId.ToString("N")];
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_lock(hashtextextended({0}, 0))", key, ct);
            try
            {
                await DeclineLockedAsync(access, mailboxId, messageId, meeting.Event, meeting.Mine, ct);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(hashtextextended({0}, 0))", key, CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>Whether a series has meetings after the away period; a rule that cannot be read counts as one that has.</summary>
    private static bool GoesOnAfter(Calendar.CalendarEvent e, DateTimeOffset until)
    {
        if (e.RecurrenceRule is null || e.Start is not { } start)
        {
            return false;
        }

        if (Calendar.RecurrenceRule.Parse(e.RecurrenceRule) is not { } rule || (rule.Until is null && rule.Count is null))
        {
            return true;
        }

        return Calendar.Recurrence.Expand(start, (e.End ?? start) - start, rule, Calendar.CalendarLimits.SeriesZone(e.TimeZone, e.AllDay),
            until, until.AddYears(50), e.ExceptionDates).Any(at => at >= until);
    }

    private async Task DeclineLockedAsync(MailboxAccess access, Guid mailboxId, Guid messageId, Calendar.CalendarEvent e, HashSet<string> mine,
        CancellationToken ct)
    {
        var answerUid = Calendar.Invites.AnswerUid(e);
        if (await db.InviteResponses.IgnoreQueryFilters().AnyAsync(r => r.MailboxId == mailboxId && (r.Uid == e.Uid || r.Uid == answerUid), ct))
        {
            return; // answered meanwhile (the same invitation delivered twice at once)
        }

        // Every new UID from a domain with DMARC was declined, each answer against the organisation's daily sending limit: a stranger
        // used up everyone's sending (BUG-336). The invitations past the bound stay for the person to answer.
        var dayAgo = DateTimeOffset.UtcNow.AddDays(-1);
        if (await db.InviteResponses.IgnoreQueryFilters().Where(r => r.MailboxId == mailboxId && r.RespondedAt > dayAgo)
                .OrderBy(r => r.RespondedAt).Take(MaxDeclinesPerDay).CountAsync(ct) >= MaxDeclinesPerDay)
        {
            return;
        }

        await invites.RespondAsync(access, messageId, e, mine, "DECLINED", sendReply: true, ct);
    }
}
