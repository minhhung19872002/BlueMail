using System.Globalization;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Mail;
using BlueMail.Application.Features.Rules;
using BlueMail.Application.Features.Sending;
using BlueMail.Domain.Calendar;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.Application.Features.Calendar;

public sealed record InvitePersonDto(string? Name, string Address, string? Response);

/// <summary>The invitation card of a message (PROMPT 6.3).</summary>
public sealed record InviteDto(
    string Method,
    string Uid,
    int Sequence,
    string? Summary,
    string? Location,
    string? Description,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    bool AllDay,
    string? TimeZone,
    bool Recurring,
    InvitePersonDto? Organizer,
    IReadOnlyList<InvitePersonDto> Attendees,
    int AttendeeCount,
    bool Cancelled,
    bool IAmOrganizer,
    bool CanRespond,
    string? MyResponse,
    DateTimeOffset? RespondedAt,
    InvitePersonDto? ProposedBy = null,
    bool ProposalAccepted = false,
    DateTimeOffset? Occurrence = null,
    bool ProposalDeclined = false,
    bool Outdated = false);

public static class InviteResponses
{
    public static readonly string[] All = ["ACCEPTED", "TENTATIVE", "DECLINED"];
    public const int MaxShownAttendees = 50;
}

public sealed record GetInviteQuery(Guid? MailboxId, Guid MessageId) : IRequest<InviteDto?>;

public sealed class GetInviteHandler(MailboxOpener opener, Invites invites) : IRequestHandler<GetInviteQuery, InviteDto?>
{
    public async Task<InviteDto?> Handle(GetInviteQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var loaded = await invites.LoadAsync(access, q.MessageId, ct);
        if (loaded is null)
        {
            return null;
        }

        // Done at delivery; here for mail that came otherwise (out of Spam, imported, from before BUG-731).
        await invites.ApplyToCalendarAsync(access, loaded.Value.Event, loaded.Value.Sender, ct, opened: true);
        return await invites.DtoAsync(access, loaded.Value.Event, loaded.Value.Mine, ct, q.MessageId);
    }
}

public sealed record RespondInviteCommand(Guid? MailboxId, Guid MessageId, string Response, bool SendReply = true,
    DateTimeOffset? ProposedStart = null, DateTimeOffset? ProposedEnd = null, string? Comment = null, DateOnly? OccurrenceDate = null) : IRequest<InviteDto>;

public sealed class RespondInviteValidator : AbstractValidator<RespondInviteCommand>
{
    public RespondInviteValidator()
    {
        RuleFor(x => x.Comment).MaximumLength(2000).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Response).Must(InviteResponses.All.Contains).WithErrorCode("invalid_response");
        // Outlook: "Tentative" or "Decline" and propose new time; both times or neither.
        RuleFor(x => x).Must(x => x.ProposedStart is null == x.ProposedEnd is null).WithErrorCode("event_times");
        RuleFor(x => x).Must(x => x.ProposedStart is null || (x.ProposedEnd > x.ProposedStart && x.ProposedEnd - x.ProposedStart <= TimeSpan.FromDays(31)))
            .WithErrorCode("event_times");
        RuleFor(x => x.Response).Must(r => r is "TENTATIVE" or "DECLINED").When(x => x.ProposedStart is not null).WithErrorCode("invalid_response");
        RuleFor(x => x.SendReply).Equal(true).When(x => x.ProposedStart is not null).WithErrorCode("invalid_response");
        // Outlook proposes a new time for one occurrence of a series, never for the whole series.
        RuleFor(x => x.OccurrenceDate).Null().When(x => x.ProposedStart is null).WithErrorCode("invalid_response");
    }
}

public sealed class RespondInviteHandler(MailboxOpener opener, Invites invites) : IRequestHandler<RespondInviteCommand, InviteDto>
{
    public async Task<InviteDto> Handle(RespondInviteCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        if ((access.Rights & (MailboxRights.Write | MailboxRights.SendAs)) != (MailboxRights.Write | MailboxRights.SendAs))
        {
            throw AppException.Forbidden("mailbox_read_only");
        }

        var loaded = await invites.LoadAsync(access, c.MessageId, ct) ?? throw AppException.NotFound("invite_not_found");
        var proposal = c.ProposedStart is { } ps && c.ProposedEnd is { } pe ? (ps.ToUniversalTime(), pe.ToUniversalTime()) : ((DateTimeOffset, DateTimeOffset)?)null;
        return await invites.RespondAsync(access, c.MessageId, loaded.Event, loaded.Mine, c.Response, c.SendReply, ct, proposal, c.Comment, c.OccurrenceDate);
    }
}

/// <summary>The organizer turns down a guest's proposed time (iTIP DECLINECOUNTER): the meeting stays, the guest is told.</summary>
public sealed record DeclineProposalCommand(Guid? MailboxId, Guid MessageId, string? Comment = null) : IRequest<InviteDto>;

public sealed class DeclineProposalValidator : AbstractValidator<DeclineProposalCommand>
{
    public DeclineProposalValidator() => RuleFor(x => x.Comment).MaximumLength(2000).WithErrorCode(ValidationCodes.TooLong);
}

public sealed class DeclineProposalHandler(MailboxOpener opener, Invites invites) : IRequestHandler<DeclineProposalCommand, InviteDto>
{
    public async Task<InviteDto> Handle(DeclineProposalCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        if ((access.Rights & (MailboxRights.Write | MailboxRights.SendAs)) != (MailboxRights.Write | MailboxRights.SendAs))
        {
            throw AppException.Forbidden("mailbox_read_only");
        }

        var loaded = await invites.LoadAsync(access, c.MessageId, ct) ?? throw AppException.NotFound("invite_not_found");
        return await invites.DeclineProposalAsync(access, c.MessageId, loaded.Event, loaded.Mine, c.Comment, ct);
    }
}

/// <summary>The organizer accepts a guest's proposed time: the meeting moves there and every guest gets the update.</summary>
public sealed record AcceptProposalCommand(Guid? MailboxId, Guid MessageId) : IRequest<InviteDto>;

public sealed class AcceptProposalHandler(MailboxOpener opener, Invites invites) : IRequestHandler<AcceptProposalCommand, InviteDto>
{
    public async Task<InviteDto> Handle(AcceptProposalCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        if ((access.Rights & (MailboxRights.Write | MailboxRights.SendAs)) != (MailboxRights.Write | MailboxRights.SendAs))
        {
            throw AppException.Forbidden("mailbox_read_only"); // it moves the meeting and mails every guest, like the other answers
        }

        var loaded = await invites.LoadAsync(access, c.MessageId, ct) ?? throw AppException.NotFound("invite_not_found");
        return await invites.AcceptProposalAsync(access, loaded.Event, loaded.Mine, ct);
    }
}

/// <summary>
/// Meeting invitations in mail (iMIP, RFC 6047): reads the event of a message, records the user's answer per event UID
/// and sends the iTIP REPLY (RFC 5546 3.2.3) to the organizer, with a copy in Sent.
/// </summary>
public sealed partial class Invites(PgMailStore store, BlueMailDbContext db, SystemMail mail, BmSettings settings, Calendars calendars, RoomBooker rooms)
{
    /// <summary>
    /// The start of the series' occurrence on <paramref name="date"/> as the reader sees it (a date in <paramref name="readerZone"/>,
    /// the zone the web app shows times in), or null when the series has none that day (not in the rule, or removed with EXDATE).
    /// The series itself is expanded in its own zone, so its wall time holds across daylight-saving changes.
    /// </summary>
    public static DateTimeOffset? OccurrenceOn(CalendarEvent e, DateOnly date, TimeZoneInfo readerZone)
    {
        if (e.RecurrenceRule is null || e.Start is not { } start || RecurrenceRule.Parse(e.RecurrenceRule) is not { } rule)
        {
            return null;
        }

        var eventZone = CalendarLimits.SeriesZone(e.TimeZone, e.AllDay);
        var seen = e.AllDay ? TimeZoneInfo.Utc : readerZone; // all-day events are dates, not times
        var local = date.ToDateTime(TimeOnly.MinValue);
        var from = new DateTimeOffset(local, seen.GetUtcOffset(local));
        var duration = (e.End ?? start) - start;
        return Recurrence.Expand(start, duration, rule, eventZone, from - duration, from.AddDays(1), e.ExceptionDates)
            .Where(s => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s, seen).DateTime) == date)
            .Select(s => (DateTimeOffset?)s).FirstOrDefault();
    }

    /// <summary>The zone times are shown in to this user: theirs, else the organisation's default, else <paramref name="fallback"/>.</summary>
    public async Task<TimeZoneInfo> ReaderZoneAsync(MailboxAccess access, string? fallback, CancellationToken ct)
    {
        var userZone = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == access.ActorUserId).Select(u => u.TimeZone).FirstOrDefaultAsync(ct);
        var tenantZone = await db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == access.TenantId).Select(x => x.DefaultTimeZone).FirstOrDefaultAsync(ct);
        return CalendarLimits.Zone(userZone ?? tenantZone ?? fallback);
    }

    /// <summary>The UID of the event an accepted proposal splits off a series: fixed, so accepting twice finds it again.</summary>
    public static string SplitUid(string seriesUid, DateTimeOffset occurrence)
    {
        var suffix = "-" + occurrence.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        return (seriesUid.Length + suffix.Length > 255 ? seriesUid[..(255 - suffix.Length)] : seriesUid) + suffix;
    }

    /// <summary>The series and the time a UID of <see cref="SplitUid"/> names; null for any other.</summary>
    public static (string Uid, DateTimeOffset At)? SplitOf(string uid) =>
        SplitSuffix().Match(uid) is { Success: true } split
        && DateTimeOffset.TryParseExact(split.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? (uid[..split.Index], at) : null;

    /// <summary>What an answer is kept under: one meeting of a series has an answer of its own (BUG-550).</summary>
    public static string AnswerUid(CalendarEvent e) => e.RecurrenceAt is { } at ? SplitUid(e.Uid, at) : e.Uid;

    /// <summary>
    /// The From address when it can be believed: not when DMARC failed, and an address of our own domains only when the message
    /// came from inside (no MX results) or passed DMARC: from outside, anyone can write it (BUG-191, BUG-192).
    /// </summary>
    private async Task<string?> VerifiedSenderAsync(Guid tenant, string? from, string? authResults, CancellationToken ct) =>
        await Mail.SenderProof.FromProvenAsync(db, tenant, from, authResults, ct) ? from : null;

    /// <summary>
    /// The meeting a message carries, the addresses I send from, and who sent it: the From address, or null when DMARC failed
    /// (a sender that cannot be believed changes nothing in a calendar, BUG-184).
    /// </summary>
    public async Task<(CalendarEvent Event, HashSet<string> Mine, string? Sender)?> LoadAsync(MailboxAccess access, Guid messageId, CancellationToken ct)
    {
        var m = await store.GetMessageAsync(access, messageId, ct) ?? throw AppException.NotFound("message_not_found");
        var content = await store.GetContentAsync(access, messageId, ct);
        var text = content?.Calendar;
        // Some senders attach the invitation as an .ics file instead of a text/calendar alternative; read that too.
        // The stored size first: a stranger's ".ics" of 50 MB was decoded whole each time the card was shown.
        if (text is null && m.Attachments.FirstOrDefault(IsCalendarFile) is { } file && file.Size <= ICalendar.MaxLength
            && await store.GetPartAsync(access, messageId, file.PartPath, ct) is { } part && part.Content.Length <= ICalendar.MaxLength)
        {
            text = System.Text.Encoding.UTF8.GetString(part.Content);
        }

        if (text is null || ICalendar.Parse(text, await ReaderZoneAsync(access, null, ct)) is not { } e)
        {
            return null;
        }

        // In a shared mailbox "me" is the shared mailbox: an answer never goes out from the member's own address (BUG-205).
        // A colleague let into someone's mailbox answers for its owner, in the owner's calendar (MailboxAccess.PersonId).
        // In one's own mailbox it is the person, not a shared mailbox they may send as that is invited too (BUG-686).
        var identity = await Mail.MailboxIdentity.OfAsync(db, access, ct);
        var mine = (identity.Shared ? identity.Addresses : await Mail.MailboxIdentity.SelfAddressesAsync(db, access, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sender = await VerifiedSenderAsync(access.TenantId, m.From?.Address, m.AuthResults, ct);
        if (e.Method is "REPLY" or "COUNTER" or "REFRESH")
        {
            // An answer, a proposal or a request for the latest version speaks for its sender only: nobody proposes a time in a
            // guest's name, or has the organizer mail a guest again and again (BUG-184).
            e = e with { Attendees = [.. e.Attendees.Where(a => sender is not null && a.Address.Equals(sender, StringComparison.OrdinalIgnoreCase))] };
        }

        return (e, mine, sender);
    }

    /// <summary>An attachment that holds an iCalendar object (by type or by the .ics name), not infected.</summary>
    public static bool IsCalendarFile(AttachmentInfo a) =>
        a.VirusStatus != VirusStatus.Infected && a.Size <= ICalendar.MaxLength
        && (a.ContentType.StartsWith("text/calendar", StringComparison.OrdinalIgnoreCase) || a.ContentType.Equals("application/ics", StringComparison.OrdinalIgnoreCase)
            || (a.FileName?.EndsWith(".ics", StringComparison.OrdinalIgnoreCase) ?? false));

    public Task ApplyToCalendarAsync(MailboxAccess access, CalendarEvent e, string? sender, CancellationToken ct, bool opened = false) =>
        calendars.ApplyFromMailAsync(access.TenantId, access.PersonId, e, sender, ct, opened);

    /// <summary>Marks a COUNTER the organizer turned down (an IMAP keyword on that message, with \Answered).</summary>
    public const string ProposalDeclinedKeyword = "$ProposalDeclined";

    public async Task<InviteDto> DtoAsync(MailboxAccess access, CalendarEvent e, HashSet<string> mine, CancellationToken ct, Guid? messageId = null)
    {
        if (e.Method == "DECLINECOUNTER" && e.Summary is null
            && await db.CalendarItems.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.TenantId == access.TenantId && x.UserId == access.PersonId && x.Uid == e.Uid && x.DeletedAt == null, ct) is { } mineItem)
        {
            // A DECLINECOUNTER names only the meeting (RFC 5546 3.2.8): show it as it stands in my calendar, at the meeting I proposed to move.
            var at = e.RecurrenceAt ?? mineItem.StartAt;
            e = e with
            {
                Summary = mineItem.Summary, Location = mineItem.Location, Start = at, End = at + (mineItem.EndAt - mineItem.StartAt), AllDay = mineItem.AllDay,
                TimeZone = mineItem.TimeZone,
            };
        }

        var answerUid = AnswerUid(e);
        var saved = await db.InviteResponses.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(r => r.TenantId == access.TenantId && r.MailboxId == access.MailboxId && r.Uid == answerUid, ct);
        var iAmOrganizer = e.Organizer is { } o && mine.Contains(o.Address);
        var meAttending = e.Attendees.FirstOrDefault(a => mine.Contains(a.Address));
        var cancelled = e.Method == "CANCEL" || e.Status == "CANCELLED";
        // An answer given to an older version of the event no longer counts once the organizer changed it.
        var myResponse = saved is not null && saved.Sequence >= e.Sequence ? saved.Response
            : meAttending?.PartStat is "ACCEPTED" or "TENTATIVE" or "DECLINED" && e.Method != "REQUEST" ? meAttending.PartStat : null;
        // A COUNTER to my meeting: who proposed, and whether the meeting already sits at that time.
        InvitePersonDto? proposedBy = null;
        var accepted = false;
        if (e.Method == "COUNTER" && iAmOrganizer && e.Attendees.FirstOrDefault() is { } guest)
        {
            proposedBy = new InvitePersonDto(guest.Name, guest.Address, guest.PartStat);
            // A proposal for one occurrence is accepted when the event split off for it sits at the proposed time.
            var uid = e.RecurrenceAt is { } occ ? SplitUid(e.Uid, occ) : e.Uid;
            var item = await db.CalendarItems.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.TenantId == access.TenantId && x.UserId == access.PersonId && x.Uid == uid && x.IsOrganizer && x.DeletedAt == null, ct);
            accepted = item is not null && e.Start is { } ps && item.StartAt == ps.ToUniversalTime() && (e.End is null || item.EndAt == e.End.Value.ToUniversalTime());
        }

        var declined = proposedBy is not null && messageId is { } mid && await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(m => m.Id == mid && m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && m.Keywords.Contains(ProposalDeclinedKeyword), ct);

        var outdated = messageId is { } shown && await OutdatedAsync(access, shown, e, ct);
        return new InviteDto(e.Method, e.Uid, e.Sequence, e.Summary, e.Location, e.Description, e.Start, e.End, e.AllDay, e.TimeZone, e.RecurrenceRule is not null,
            e.Organizer is { } org ? new InvitePersonDto(org.Name, org.Address, null) : null,
            e.Attendees.Take(InviteResponses.MaxShownAttendees).Select(a => new InvitePersonDto(a.Name, a.Address, a.PartStat)).ToList(), e.Attendees.Count,
            cancelled, iAmOrganizer, e.Method == "REQUEST" && !cancelled && !outdated && !iAmOrganizer && e.Organizer is not null,
            myResponse, saved is not null && saved.Sequence >= e.Sequence ? saved.RespondedAt : null, proposedBy, accepted && !declined, e.RecurrenceAt, declined, outdated);
    }

    /// <summary>
    /// Outlook's "Decline" on a new time proposal: the organizer sends DECLINECOUNTER (RFC 5546 3.2.8) to the guest who proposed it,
    /// with an optional note; the meeting does not move. The proposal message is marked so the card says it was declined.
    /// </summary>
    public async Task<InviteDto> DeclineProposalAsync(MailboxAccess access, Guid messageId, CalendarEvent e, HashSet<string> mine, string? comment, CancellationToken ct)
    {
        if (e.Method != "COUNTER" || e.Organizer is not { } o || !mine.Contains(o.Address) || e.Attendees.FirstOrDefault() is not { } guest)
        {
            throw AppException.BadRequest("invite_cannot_respond");
        }

        var m = await store.GetMessageAsync(access, messageId, ct) ?? throw AppException.NotFound("message_not_found");
        var done = await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.Id == messageId && x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.Keywords.Contains(ProposalDeclinedKeyword), ct);
        if (!done)
        {
            var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == access.PersonId, ct);
            var name = o.Name ?? user.DisplayName;
            var culture = CultureInfo.GetCultureInfo(user.Locale ?? "en");
            var args = new Dictionary<string, object?> { ["name"] = name, ["summary"] = e.Summary ?? "" };
            var now = DateTimeOffset.UtcNow;
            var bytes = new MessageBuilder
            {
                From = new MailboxAddress(name, o.Address),
                To = [new MailboxAddress(guest.Name, guest.Address)],
                Subject = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("invite.declinecounter.subject", culture), culture, args),
                MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
                Date = now,
                InReplyTo = m.RfcMessageId,
                References = m.RfcMessageId is null ? [] : [m.RfcMessageId],
                TextBody = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("invite.declinecounter.body", culture), culture, args)
                           + (string.IsNullOrWhiteSpace(comment) ? "" : "\r\n\r\n" + comment.Trim() + "\r\n"),
                Calendar = ("DECLINECOUNTER", ICalendar.DeclineCounter(e, new CalendarPerson(guest.Name, guest.Address, null, null), now, comment)),
            }.ToBytes();
            var signed = await mail.SignAsync(access.TenantId, o.Address[(o.Address.LastIndexOf('@') + 1)..], bytes, ct);
            if (!await mail.SendAsync(access.TenantId, access.ActorUserId, o.Address, guest.Address, signed, notification: false, user.Locale, null, ct))
            {
                throw AppException.BadRequest("invite_organizer_unreachable");
            }

            await OutgoingDispatcher.DeliverRawAsync(store, access.TenantId, signed, new MailboxDelivery(access.MailboxId, [SystemLabels.Sent], Seen: true), ct);
            await store.ApplyAsync(access, [messageId], new MessageChange { Answered = true, AddKeywords = [ProposalDeclinedKeyword] }, ct);
        }

        return await DtoAsync(access, e, mine, ct, messageId);
    }

    public async Task<InviteDto> AcceptProposalAsync(MailboxAccess access, CalendarEvent e, HashSet<string> mine, CancellationToken ct)
    {
        if (e.Method != "COUNTER" || e.Organizer is not { } o || !mine.Contains(o.Address) || e.Start is not { } start || e.End is not { } end || end <= start)
        {
            throw AppException.BadRequest("invite_cannot_respond");
        }

        var item = await db.CalendarItems.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == access.TenantId && x.UserId == access.PersonId && x.Uid == e.Uid && x.IsOrganizer && x.DeletedAt == null, ct)
            ?? throw AppException.NotFound("event_not_found");
        if (e.Attendees.FirstOrDefault() is not { } proposer
            || !Calendars.People(item.Attendees).Any(p => p.Address.Equals(proposer.Address, StringComparison.OrdinalIgnoreCase)))
        {
            throw AppException.BadRequest("invite_cannot_respond"); // only a guest of the meeting, writing for themselves, proposes (BUG-184)
        }

        if (item.RecurrenceRule is not null)
        {
            // A proposal for the whole series is not accepted from mail (Outlook never sends one); one occurrence is split off.
            if (e.RecurrenceAt is not { } occurrence)
            {
                throw AppException.BadRequest("invite_cannot_respond");
            }

            await SplitOccurrenceAsync(access, item, occurrence.ToUniversalTime(), start.ToUniversalTime(), end.ToUniversalTime(), ct);
            return await DtoAsync(access, e, mine, ct);
        }

        if (item.StartAt != start.ToUniversalTime() || item.EndAt != end.ToUniversalTime())
        {
            var organizer = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == access.PersonId, ct);
            await calendars.RequireAllowanceAsync(organizer, ct, Calendars.People(item.Attendees));
            item.StartAt = start.ToUniversalTime();
            item.EndAt = end.ToUniversalTime();
            await Calendars.RaiseSequenceAsync(db, item, ct);
            // Everyone answers the new time again (RFC 5546 3.2.2.1); the proposer's tentative yes stays theirs to give.
            var people = Calendars.People(item.Attendees).Select(p => p with { Response = "NEEDS-ACTION" }).ToList();
            item.Attendees = System.Text.Json.JsonSerializer.Serialize(people, Calendars.Json);
            await db.SaveChangesAsync(ct);
            // The rooms move with the meeting: they stayed booked at the old time, and others could take them at the new one (BUG-549).
            var (answered, roomAddresses) = await rooms.BookAsync(item, people, ct);
            if (roomAddresses.Count > 0)
            {
                await Calendars.ChangePeopleAsync(db, item, now => Calendars.WithRooms(now, answered, roomAddresses), ct);
            }

            await calendars.SendAsync(organizer, item, "REQUEST", people.Where(p => !roomAddresses.Contains(p.Address)).ToList(), ct);
        }

        return await DtoAsync(access, e, mine, ct);
    }

    /// <summary>
    /// Outlook "Accept proposal" for one occurrence: that time leaves the series (EXDATE) and becomes
    /// a meeting of its own at the proposed time, which every guest is told of and answers again.
    /// </summary>
    private async Task SplitOccurrenceAsync(MailboxAccess access, CalendarItem series, DateTimeOffset occurrence, DateTimeOffset start, DateTimeOffset end,
        CancellationToken ct)
    {
        var organizer = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == access.PersonId, ct);
        var uid = SplitUid(series.Uid, occurrence);
        var split = await db.CalendarItems.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == access.TenantId && x.UserId == access.PersonId && x.Uid == uid && x.DeletedAt == null, ct);
        if (split is null || split.StartAt != start || split.EndAt != end)
        {
            await calendars.RequireAllowanceAsync(organizer, ct, Calendars.People((split ?? series).Attendees));
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct); // out of the series and a meeting of its own: both or neither
        if (split is null)
        {
            var duration = series.EndAt - series.StartAt;
            var inSeries = Recurrence.Expand(series.StartAt, duration, RecurrenceRule.Parse(series.RecurrenceRule), CalendarLimits.SeriesZone(series.TimeZone, series.AllDay),
                occurrence, occurrence.AddTicks(1), series.ExceptionDates).Contains(occurrence);
            if (!inSeries)
            {
                throw AppException.BadRequest("invite_no_occurrence");
            }

            if (!await CalendarLimits.HasRoomAsync(db, series.UserId, ct))
            {
                throw AppException.BadRequest("too_many_events");
            }

            if (!await Calendars.ExcludeAsync(db, series, occurrence, ct))
            {
                throw AppException.BadRequest("invite_no_occurrence");
            }

            split = new CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = series.TenantId, UserId = series.UserId, Uid = uid, IsOrganizer = true,
                OrganizerEmail = series.OrganizerEmail, OrganizerName = series.OrganizerName, Summary = series.Summary, Location = series.Location,
                Description = series.Description, AllDay = series.AllDay, TimeZone = series.TimeZone, ReminderMinutes = series.ReminderMinutes,
                Color = series.Color, ShowAs = series.ShowAs, Private = series.Private, Status = series.Status, Attendees = series.Attendees,
                Sequence = series.Sequence,
            };
            db.CalendarItems.Add(split);
        }
        else if (split.StartAt == start && split.EndAt == end)
        {
            return; // already accepted
        }
        else
        {
            await Calendars.RaiseSequenceAsync(db, split, ct);
        }

        split.StartAt = start;
        split.EndAt = end;
        // Everyone answers the new time again (RFC 5546 3.2.2.1).
        var people = Calendars.People(split.Attendees).Select(p => p with { Response = "NEEDS-ACTION" }).ToList();
        split.Attendees = System.Text.Json.JsonSerializer.Serialize(people, Calendars.Json);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await rooms.ReleaseAsync(series.Id, occurrence, ct);
        var (answered, roomAddresses) = await rooms.BookAsync(split, people, ct);
        if (roomAddresses.Count > 0)
        {
            split.Attendees = System.Text.Json.JsonSerializer.Serialize(answered, Calendars.Json);
            await db.SaveChangesAsync(ct);
        }

        await calendars.TellOfOneAsync(organizer, series, split, answered.Where(p => !roomAddresses.Contains(p.Address)).ToList(), [], ct);
    }

    public async Task<InviteDto> RespondAsync(MailboxAccess access, Guid messageId, CalendarEvent e, HashSet<string> mine, string response, bool sendReply,
        CancellationToken ct, (DateTimeOffset Start, DateTimeOffset End)? proposal = null, string? comment = null, DateOnly? occurrenceDate = null)
    {
        if (await OutdatedAsync(access, messageId, e, ct))
        {
            throw AppException.BadRequest("invite_outdated");
        }

        if (proposal is not null && e.RecurrenceRule is not null)
        {
            // Outlook: a new time is proposed for one occurrence of a series, not for the series.
            if (occurrenceDate is not { } date)
            {
                throw AppException.BadRequest("invite_cannot_propose_series");
            }

            var occurrence = OccurrenceOn(e, date, await ReaderZoneAsync(access, e.TimeZone, ct)) ?? throw AppException.BadRequest("invite_no_occurrence");
            if (e.Method != "REQUEST" || e.Organizer is not { } seriesOrganizer || mine.Contains(seriesOrganizer.Address) || e.Status == "CANCELLED")
            {
                throw AppException.BadRequest("invite_cannot_respond");
            }

            // The answer to the series stays as it was: the proposal is about that one time only.
            await SendReplyAsync(access, messageId, e with { RecurrenceAt = occurrence }, mine, seriesOrganizer, response, ct, proposal, comment);
            return await DtoAsync(access, e, mine, ct);
        }

        if (e.Method != "REQUEST" || e.Organizer is not { } organizer || mine.Contains(organizer.Address))
        {
            throw AppException.BadRequest("invite_cannot_respond");
        }

        if (e.Method == "CANCEL" || e.Status == "CANCELLED")
        {
            throw AppException.BadRequest("invite_cancelled");
        }

        // Yes / Maybe put it in the calendar; No hides it there. Before the answer is kept: one refused here replaced the answer to the
        // meeting as it stands (BUG-728).
        await calendars.SaveAnsweredAsync(access.TenantId, access.PersonId, e, response, ct);
        await SaveAsync(access, e, response, ct);
        if (sendReply)
        {
            await SendReplyAsync(access, messageId, e, mine, organizer, response, ct, proposal, comment);
        }

        return await DtoAsync(access, e, mine, ct);
    }

    /// <summary>
    /// Whether the organizer sent a later version of this meeting, or cancelled it, since (BUG-728): the old invitation put it in the
    /// calendar at a time it no longer has. Only mail that is the organizer's counts: a guest knows the UID too.
    /// </summary>
    private async Task<bool> OutdatedAsync(MailboxAccess access, Guid messageId, CalendarEvent e, CancellationToken ct)
    {
        if (e.Method != "REQUEST" || e.Organizer is not { } o || e.RecurrenceAt is not null || e.RecurrenceId is not null)
        {
            return false;
        }

        var organizer = o.Address.Trim().ToLowerInvariant();
        var records = db.InviteMessages.IgnoreQueryFilters().AsNoTracking().Where(x => x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.Uid == e.Uid);
        var received = await records.Where(x => x.MessageId == messageId).Select(x => (DateTimeOffset?)x.ReceivedAt).FirstOrDefaultAsync(ct) ?? DateTimeOffset.UnixEpoch;
        var later = await (from x in records
                           join m in db.Messages.IgnoreQueryFilters().AsNoTracking() on x.MessageId equals m.Id
                           where m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && x.MessageId != messageId && m.FromAddr!.ToLower() == organizer
                                 && ((x.Sequence > e.Sequence && (x.Method == "REQUEST" || x.Method == "CANCEL"))
                                     || (x.Sequence == e.Sequence && x.Method == "CANCEL" && x.ReceivedAt > received))
                           orderby x.Sequence descending, x.ReceivedAt descending
                           select new { m.FromAddr, m.AuthResults }).Take(10).ToListAsync(ct);
        foreach (var x in later)
        {
            if (await VerifiedSenderAsync(access.TenantId, x.FromAddr, x.AuthResults, ct) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Outlook's "decline" when a guest deletes a meeting (BUG-730): the organizer went on counting on them. Written from the calendar,
    /// so it works when the invitation itself is gone. <paramref name="occurrence"/>: one meeting of the series only.
    /// </summary>
    public async Task DeclineDeletedAsync(MailboxAccess access, CalendarItem item, DateTimeOffset? occurrence, CancellationToken ct)
    {
        var (uid, at) = (item.Uid, occurrence);
        // A changed meeting of a series is kept under the series' UID and its time (SplitUid); an older BlueMail sent it as a meeting of
        // its own under that same UID, and then its invitation is on record.
        if (at is null && SplitOf(uid) is { } split
            && !await db.InviteMessages.IgnoreQueryFilters().AnyAsync(x => x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.Uid == uid, ct))
        {
            (uid, at) = (split.Uid, split.At);
        }

        var start = occurrence ?? item.StartAt;
        var organizer = new CalendarPerson(item.OrganizerName, item.OrganizerEmail!, null, null);
        var e = new CalendarEvent("REQUEST", uid, item.Sequence, item.Summary, item.Location, null, start, start + (item.EndAt - item.StartAt), item.AllDay, item.TimeZone,
            at is null ? item.RecurrenceRule : null, null, organizer,
            [.. Calendars.People(item.Attendees).Select(p => new CalendarPerson(p.Name, p.Address, p.Response, null))], item.Status) { RecurrenceAt = at };
        var mine = (await Mail.MailboxIdentity.SelfAddressesAsync(db, access, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await SendReplyAsync(access, null, e, mine, organizer, "DECLINED", ct);
        await SaveAsync(access, e, "DECLINED", ct);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"-(\d{8}T\d{6}Z)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SplitSuffix();

    private async Task SaveAsync(MailboxAccess access, CalendarEvent e, string response, CancellationToken ct)
    {
        // One row per (mailbox, UID); answering again (or a newer version) overwrites it.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mail.invite_responses (id, tenant_id, mailbox_id, uid, sequence, response, responded_at)
            VALUES ({Guid.NewGuid()}, {access.TenantId}, {access.MailboxId}, {AnswerUid(e)}, {e.Sequence}, {response}, now())
            ON CONFLICT (mailbox_id, uid) DO UPDATE SET sequence = excluded.sequence, response = excluded.response, responded_at = excluded.responded_at
            """, ct);
    }

    private async Task SendReplyAsync(MailboxAccess access, Guid? messageId, CalendarEvent e, HashSet<string> mine, CalendarPerson organizer, string response,
        CancellationToken ct, (DateTimeOffset Start, DateTimeOffset End)? proposal = null, string? comment = null)
    {
        var m = messageId is { } id ? await store.GetMessageAsync(access, id, ct) ?? throw AppException.NotFound("message_not_found") : null;
        // Answer as the address that was invited, when it is one of mine; otherwise as the address the mail came to.
        var invited = e.Attendees.FirstOrDefault(a => mine.Contains(a.Address));
        var fromAddress = invited?.Address ?? m?.To.Concat(m.Cc).Select(a => a.Address).FirstOrDefault(mine.Contains);
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == access.PersonId, ct);
        fromAddress ??= mine.Contains(user.PrimaryEmail) ? user.PrimaryEmail : mine.First();
        var name = invited?.Name ?? user.DisplayName;
        var culture = CultureInfo.GetCultureInfo(user.Locale ?? "en");
        var args = new Dictionary<string, object?> { ["name"] = name, ["summary"] = e.Summary ?? "" };
        var key = proposal is null ? "invite.reply." + response.ToLowerInvariant() : "invite.counter";
        if (proposal is { } p)
        {
            // The user's zone, else the organisation's default (as everywhere else), else the event's.
            var tenantZone = await db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == access.TenantId).Select(x => x.DefaultTimeZone).FirstOrDefaultAsync(ct);
            var zone = CalendarLimits.Zone(user.TimeZone ?? tenantZone ?? e.TimeZone);
            args["when"] = TimeZoneInfo.ConvertTime(p.Start, zone).ForMail("f", culture) + " – " + TimeZoneInfo.ConvertTime(p.End, zone).ForMail("t", culture);
        }

        var now = DateTimeOffset.UtcNow;
        var bytes = new MessageBuilder
        {
            From = new MailboxAddress(name, fromAddress),
            To = [new MailboxAddress(organizer.Name, organizer.Address)],
            Subject = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get(key + ".subject", culture), culture, args),
            MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            Date = now,
            InReplyTo = m?.RfcMessageId,
            References = m?.RfcMessageId is { } answered ? [answered] : [],
            TextBody = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get(key + ".body", culture), culture, args)
                       + (string.IsNullOrWhiteSpace(comment) ? "" : "\r\n\r\n" + comment.Trim() + "\r\n"),
            Calendar = proposal is { } pr
                ? ("COUNTER", ICalendar.Counter(e, new CalendarPerson(name, fromAddress, response, null), response, pr.Start, pr.End, now))
                : ("REPLY", ICalendar.Reply(e, new CalendarPerson(name, fromAddress, response, null), response, now, comment)),
        }.ToBytes();
        var signed = await mail.SignAsync(access.TenantId, fromAddress[(fromAddress.LastIndexOf('@') + 1)..], bytes, ct);
        if (!await mail.SendAsync(access.TenantId, access.ActorUserId, fromAddress, organizer.Address, signed, notification: false, user.Locale, null, ct))
        {
            throw AppException.BadRequest("invite_organizer_unreachable");
        }

        // Like Outlook: the answer is kept in Sent.
        await OutgoingDispatcher.DeliverRawAsync(store, access.TenantId, signed, new MailboxDelivery(access.MailboxId, [SystemLabels.Sent], Seen: true), ct);
    }
}
