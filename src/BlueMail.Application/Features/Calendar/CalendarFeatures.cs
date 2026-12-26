using System.Globalization;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Rules;
using BlueMail.Domain.Calendar;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Mime;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Calendar;

public sealed record AttendeeDto(string? Name, string Address, string? Response);

/// <summary>One occurrence of an event in the requested window (a single event has one).</summary>
public sealed record EventOccurrenceDto(
    Guid Id,
    string Uid,
    string Summary,
    string? Location,
    string? Description,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool AllDay,
    string TimeZone,
    string? RecurrenceRule,
    bool Recurring,
    bool IsOrganizer,
    string? OrganizerEmail,
    string? OrganizerName,
    IReadOnlyList<AttendeeDto> Attendees,
    string? MyResponse,
    string Status,
    int? ReminderMinutes,
    string? Color,
    string ShowAs = "BUSY",
    bool Private = false,
    string Kind = "EVENT",
    // The first time of a series: "the whole series" is changed from there, not from the time that was opened (BUG-651).
    DateTimeOffset? SeriesStart = null);

public static class CalendarLimits
{
    /// <summary>
    /// Items one calendar holds (BUG-327). Nothing bounded them and they are outside the mailbox quota: a loop of creates,
    /// invitations answered or bookings found in mail grew a person's calendar, and every view of it, without end.
    /// </summary>
    public const int MaxItems = 50_000;

    /// <summary>Occurrences and text of one calendar view; later ones are left out (BUG-374).</summary>
    public const int MaxViewOccurrences = 5000;

    public const int MaxViewChars = 4_000_000;

    /// <summary>How long a deleted item stays (a REFRESH of a deleted meeting is answered with its cancellation, BUG-327).</summary>
    public static readonly TimeSpan DeletedKept = TimeSpan.FromDays(90);

    public static async Task<bool> HasRoomAsync(BlueMailDbContext db, Guid userId, CancellationToken ct) =>
        await db.CalendarItems.IgnoreQueryFilters().Where(x => x.UserId == userId && x.DeletedAt == null).OrderBy(x => x.Id).Take(MaxItems).CountAsync(ct) < MaxItems;

    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(400);
    public const int MaxAttendees = 100;
    public static readonly string[] Colors = ["blue", "green", "red", "purple", "orange", "teal", "gray"];
    public static readonly int[] Reminders = [0, 5, 10, 15, 30, 60, 120, 1440];

    /// <summary>
    /// The zone a series repeats in. All-day events are dates kept at midnight UTC: in New York that is the evening before, so
    /// "every Monday" fell on Tuesdays (BUG-607).
    /// </summary>
    public static TimeZoneInfo SeriesZone(string? id, bool allDay) => allDay ? TimeZoneInfo.Utc : Zone(id);

    public static TimeZoneInfo Zone(string? id) => id is not null && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : TimeZoneInfo.Utc;
}

// ---------- read ----------

/// <summary>Occurrences in [From, To) of the caller's calendar, or of <paramref name="Owner"/>'s when it is shared with them.</summary>
public sealed record ListEventsQuery(DateTimeOffset From, DateTimeOffset To, Guid? Owner = null) : IRequest<IReadOnlyList<EventOccurrenceDto>>;

public sealed class ListEventsValidator : AbstractValidator<ListEventsQuery>
{
    public ListEventsValidator() =>
        RuleFor(x => x).Must(q => q.To > q.From && q.To - q.From <= CalendarLimits.MaxWindow).WithErrorCode("calendar_window");
}

public sealed partial class ListEventsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListEventsQuery, IReadOnlyList<EventOccurrenceDto>>
{
    public async Task<IReadOnlyList<EventOccurrenceDto>> Handle(ListEventsQuery q, CancellationToken ct)
    {
        // Single events overlapping the window, and every recurring event that started before its end.
        // (PostgreSQL timestamptz parameters must be UTC.)
        var from = q.From.ToUniversalTime();
        var to = q.To.ToUniversalTime();
        var owner = await CalendarPermissions.ResolveAsync(db, me, q.Owner, CalendarPermissions.View, ct);
        // Outlook "Show declined events" is about my own calendar; others never see what I declined.
        var showDeclined = owner == me.UserId && Me.MailSettings.Parse(await db.UserSettings.AsNoTracking()
            .Where(s => s.UserId == me.UserId).Select(s => s.Settings).FirstOrDefaultAsync(ct)).ShowDeclinedEvents;
        var items = await db.CalendarItems.AsNoTracking()
            .Where(e => e.UserId == owner && e.Status != "CANCELLED" && (showDeclined || e.MyResponse != "DECLINED") && e.StartAt < to
                        && (e.RecurrenceRule != null || e.EndAt > from))
            .OrderBy(e => e.StartAt).Take(5000).ToListAsync(ct);
        var result = new List<EventOccurrenceDto>();
        var budget = new ExpansionBudget(ExpansionBudget.PerRequest); // BUG-310
        var chars = (long)CalendarLimits.MaxViewChars; // and the answer itself (BUG-374)
        foreach (var e in items)
        {
            if (result.Count >= CalendarLimits.MaxViewOccurrences || chars <= 0)
            {
                break;
            }

            var duration = e.EndAt - e.StartAt;
            var rule = RecurrenceRule.Parse(e.RecurrenceRule);
            foreach (var start in Recurrence.Expand(e.StartAt, duration, rule, CalendarLimits.SeriesZone(e.TimeZone, e.AllDay), q.From, q.To, e.ExceptionDates, budget))
            {
                var dto = Calendars.Dto(e, start, start + duration);
                // Outlook "Private": someone viewing a shared calendar sees the time, never the details.
                result.Add(e.Private && owner != me.UserId ? Calendars.Masked(dto) : dto);
                chars -= 200 + e.Summary.Length + (e.Location?.Length ?? 0) + (e.Description?.Length ?? 0) + e.Attendees.Length;
                if (result.Count >= CalendarLimits.MaxViewOccurrences || chars <= 0)
                {
                    break;
                }
            }
        }

        if (owner == me.UserId)
        {
            result.AddRange(await BirthdaysAsync(q.From, q.To, ct));
            result.AddRange(await HolidaysAsync(q.From, q.To, ct));
        }

        return result.OrderBy(o => o.Start).ThenBy(o => o.Summary, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Outlook's birthdays calendar: every contact with a birthday shows on that day each year (all day, free, read-only;
    /// the id is the contact's). Only on the user's own calendar.
    /// </summary>
    private async Task<IEnumerable<EventOccurrenceDto>> BirthdaysAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var people = await db.Contacts.AsNoTracking().Where(c => c.UserId == me.UserId && !c.IsAutoSaved && (c.Birthday != null || c.Anniversary != null))
            .OrderBy(c => c.Id).Select(c => new { c.Id, c.DisplayName, c.Birthday, c.Anniversary }).Take(25_000).ToListAsync(ct);
        var culture = CultureInfo.CurrentUICulture;
        var list = new List<EventOccurrenceDto>();
        // Outlook shows contacts' anniversaries the same way as their birthdays.
        foreach (var (kind, key, color) in new[] { ("BIRTHDAY", "calendar.birthday", "purple"), ("ANNIVERSARY", "calendar.anniversary", "teal") })
        {
            var template = JsonStringLocalizerFactory.Get(key, culture);
            for (var year = from.UtcDateTime.Year; year <= to.UtcDateTime.Year; year++)
            {
                foreach (var p in people)
                {
                    if (Contacts.Birthdays.In(kind == "BIRTHDAY" ? p.Birthday : p.Anniversary, year) is not { } day)
                    {
                        continue;
                    }

                    var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                    if (start >= to || start.AddDays(1) <= from)
                    {
                        continue;
                    }

                    var summary = JsonStringLocalizerFactory.Format(template, culture, new Dictionary<string, object?> { ["name"] = p.DisplayName });
                    list.Add(new EventOccurrenceDto(p.Id, kind.ToLowerInvariant() + ":" + p.Id.ToString("N"), summary, null, null, start, start.AddDays(1), true, "UTC",
                        "FREQ=YEARLY", true, false, null, p.DisplayName, [], null, "CONFIRMED", null, color, ShowAs.Free, false, kind)); // organizer name = whose day
                }
            }
        }

        return list;
    }
}

// ---------- holidays ----------

public sealed partial class ListEventsHandler
{
    /// <summary>
    /// Outlook "Add Holidays": the chosen country's public holidays as read-only, all-day, free items (kind HOLIDAY) on the
    /// user's own calendar; the id is stable per country, holiday and year.
    /// </summary>
    private async Task<IEnumerable<EventOccurrenceDto>> HolidaysAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var json = await db.UserSettings.AsNoTracking().Where(s => s.UserId == me.UserId).Select(s => s.Settings).FirstOrDefaultAsync(ct);
        if (Me.MailSettings.Parse(json).HolidayCountry is not { } country)
        {
            return [];
        }

        var culture = CultureInfo.CurrentUICulture;
        var list = new List<EventOccurrenceDto>();
        for (var year = from.UtcDateTime.Year; year <= to.UtcDateTime.Year; year++)
        {
            foreach (var (day, code) in PublicHolidays.In(country, year))
            {
                var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                if (start >= to || start.AddDays(1) <= from)
                {
                    continue;
                }

                var id = new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"holiday:{code}:{year}")).AsSpan(0, 16));
                var summary = JsonStringLocalizerFactory.Get("calendar.holiday." + code, culture);
                list.Add(new EventOccurrenceDto(id, $"holiday:{code}:{year}", summary, null, null, start, start.AddDays(1), true, "UTC", null, false,
                    false, null, null, [], null, "CONFIRMED", null, "green", ShowAs.Free, false, "HOLIDAY"));
            }
        }

        return list;
    }
}

// ---------- write ----------

public sealed record AttendeeInput(string? Name, string Address);

public sealed record SaveEventCommand(
    Guid? Id,
    string Summary,
    string? Location,
    string? Description,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool AllDay,
    string? TimeZone,
    string? RecurrenceRule,
    IReadOnlyList<AttendeeInput>? Attendees,
    int? ReminderMinutes,
    string? Color,
    Guid? Owner = null,
    string? ShowAs = null,
    bool Private = false,
    bool UpdateOnlyChanged = false,
    DateTimeOffset? Occurrence = null) : IRequest<EventOccurrenceDto>;

public sealed class SaveEventValidator : AbstractValidator<SaveEventCommand>
{
    public SaveEventValidator()
    {
        RuleFor(x => x.Summary).NotEmpty().MaximumLength(500);
        RuleFor(x => x.Location).MaximumLength(500);
        RuleFor(x => x.Description).MaximumLength(8000);
        RuleFor(x => x).Must(x => x.End > x.Start && x.End - x.Start <= TimeSpan.FromDays(366)).WithErrorCode("event_times");
        RuleFor(x => x.TimeZone).Must(z => z is null || TimeZoneInfo.TryFindSystemTimeZoneById(z, out _)).WithErrorCode("invalid_time_zone");
        RuleFor(x => x.RecurrenceRule).Must(r => r is null || BlueMail.Application.Features.Calendar.RecurrenceRule.Parse(r) is not null)
            .WithErrorCode("invalid_recurrence");
        RuleFor(x => x.Attendees).Must(a => a is null || a.Count <= CalendarLimits.MaxAttendees).WithErrorCode("too_many_attendees");
        RuleForEach(x => x.Attendees).Must(a => Domain.Common.EmailAddress.TryParse(a.Address, out _)).WithErrorCode("invalid_address");
        RuleFor(x => x.ReminderMinutes).Must(m => m is null || CalendarLimits.Reminders.Contains(m.Value)).WithErrorCode("invalid_reminder");
        RuleFor(x => x.Color).Must(c => c is null || CalendarLimits.Colors.Contains(c)).WithErrorCode("invalid_color");
        RuleFor(x => x.ShowAs).Must(s => s is null || BlueMail.Application.Features.Calendar.ShowAs.All.Contains(s)).WithErrorCode("invalid_option");
    }
}

public sealed class SaveEventHandler(BlueMailDbContext db, ICurrentUser me, Calendars calendars, RoomBooker rooms) : IRequestHandler<SaveEventCommand, EventOccurrenceDto>
{
    public Task<EventOccurrenceDto> Handle(SaveEventCommand c, CancellationToken ct) => SaveAsync(c, null, ct);

    /// <param name="from">The series a new event was one meeting of, and its time there: its UID names the series, which takes it along when deleted (BUG-719).</param>
    private async Task<EventOccurrenceDto> SaveAsync(SaveEventCommand c, (CalendarItem Series, DateTimeOffset At)? from, CancellationToken ct)
    {
        // Someone else's calendar needs an EDIT share; meetings (guests) stay with their organizer.
        var owner = await CalendarPermissions.ResolveAsync(db, me, c.Owner, CalendarPermissions.Edit, ct);
        var delegated = owner != me.UserId;
        if (delegated && c.Attendees is { Count: > 0 })
        {
            throw AppException.BadRequest("shared_calendar_no_guests");
        }

        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == owner, ct);
        // A change of a meeting is read, numbered and saved in one go: two at once went to the guests under the same number, and guests ignore the second.
        await using var tx = c.Id is null || c.Occurrence is not null ? null : await db.Database.BeginTransactionAsync(ct);
        var mine = await Mail.MailboxIdentity.PersonalAddressesAsync(db, user, ct);
        var guests = (c.Attendees ?? []).Where(a => !mine.Contains(a.Address.Trim())).DistinctBy(a => a.Address.Trim().ToLowerInvariant())
            .Select(a => new AttendeeDto(string.IsNullOrWhiteSpace(a.Name) ? null : a.Name.Trim(), a.Address.Trim().ToLowerInvariant(), "NEEDS-ACTION")).ToList();
        CalendarItem e;
        var before = new List<AttendeeDto>();
        (string Summary, string? Location, string? Description, DateTimeOffset StartAt, DateTimeOffset EndAt, bool AllDay, string? RecurrenceRule)? detailsBefore = null;
        if (c.Id is { } seriesId && c.Occurrence is { } occurrence)
        {
            // Outlook "Open this occurrence": that time leaves the series (EXDATE) and the edited copy becomes an event of its own.
            var series = await db.CalendarItems.FirstOrDefaultAsync(x => x.Id == seriesId && x.UserId == owner && !(delegated && x.Private), ct)
                         ?? throw AppException.NotFound("event_not_found");
            if (series.RecurrenceRule is null || !series.IsOrganizer)
            {
                throw AppException.BadRequest("event_not_recurring");
            }

            // Like changing or deleting it: a meeting with guests stays with its organizer. This way sent an invitation from the owner to
            // every guest each time a delegate asked (BUG-415).
            if (delegated && Calendars.People(series.Attendees).Count > 0)
            {
                throw AppException.BadRequest("shared_calendar_no_guests");
            }

            // Asked before the occurrence leaves the series: refused after it, the meeting was gone and its guests told so (BUG-545).
            if (!await CalendarLimits.HasRoomAsync(db, owner, ct))
            {
                throw AppException.BadRequest("too_many_events");
            }

            var seriesGuests = Calendars.People(series.Attendees);
            await calendars.RequireAllowanceAsync(user, ct, guests, seriesGuests.Where(g => guests.All(p => !p.Address.Equals(g.Address, StringComparison.OrdinalIgnoreCase))));
            if (!await Calendars.ExcludeAsync(db, series, occurrence, ct))
            {
                throw AppException.NotFound("event_not_found"); // already changed or deleted, e.g. a second click: no second copy
            }

            await rooms.ReleaseAsync(series.Id, occurrence, ct);
            return await SaveAsync(c with { Id = null, Occurrence = null, RecurrenceRule = null }, (series, occurrence), ct);
        }

        if (c.Id is { } id)
        {
            // A private event of the owner is not the delegate's to change: they see only its time (BUG-194).
            e = await db.CalendarItems.FirstOrDefaultAsync(x => x.Id == id && x.UserId == owner && !(delegated && x.Private), ct) ?? throw AppException.NotFound("event_not_found");
            if (delegated && Calendars.People(e.Attendees).Count > 0)
            {
                throw AppException.BadRequest("shared_calendar_no_guests");
            }

            if (!e.IsOrganizer)
            {
                // An invitation from someone else: only my own reminder, colour, show-as and privacy can change.
                e.ReminderMinutes = c.ReminderMinutes;
                e.Color = c.Color;
                e.ShowAs = c.ShowAs ?? e.ShowAs;
                e.Private = c.Private;
                await db.SaveChangesAsync(ct);
                await tx!.CommitAsync(ct);
                return Calendars.Dto(e, e.StartAt, e.EndAt);
            }

            await Calendars.RaiseSequenceAsync(db, e, ct); // the row is mine from here to the commit...
            await db.Entry(e).ReloadAsync(ct); // ...and may have changed while I waited for it
            if (e.DeletedAt is not null)
            {
                throw AppException.NotFound("event_not_found");
            }

            before = Calendars.People(e.Attendees);
            detailsBefore = (e.Summary, e.Location, e.Description, e.StartAt, e.EndAt, e.AllDay, e.RecurrenceRule);
        }
        else
        {
            if (!await CalendarLimits.HasRoomAsync(db, owner, ct))
            {
                throw AppException.BadRequest("too_many_events");
            }

            e = new CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = me.TenantId, UserId = owner, Uid = from is { } one ? Invites.SplitUid(one.Series.Uid, one.At) : Guid.NewGuid().ToString("N") + "@bluemail",
                Sequence = from?.Series.Sequence ?? 0, // a change of the series as its guests have it
                IsOrganizer = true, OrganizerEmail = user.PrimaryEmail, OrganizerName = user.DisplayName,
            };
            db.CalendarItems.Add(e);
        }

        var zone = c.TimeZone ?? user.TimeZone ?? "UTC";
        var seriesBefore = (Start: e.StartAt, Zone: CalendarLimits.SeriesZone(e.TimeZone, e.AllDay), Rule: e.RecurrenceRule);
        e.Summary = c.Summary.Trim();
        e.Location = string.IsNullOrWhiteSpace(c.Location) ? null : c.Location.Trim();
        e.Description = string.IsNullOrWhiteSpace(c.Description) ? null : c.Description.Trim();
        e.AllDay = c.AllDay;
        // All-day events are calendar dates: kept at UTC midnight so no zone moves the day.
        e.StartAt = c.AllDay ? new DateTimeOffset(c.Start.Date, TimeSpan.Zero) : c.Start.ToUniversalTime();
        e.EndAt = c.AllDay ? new DateTimeOffset(c.End.Date, TimeSpan.Zero) : c.End.ToUniversalTime();
        if (c.AllDay && e.EndAt <= e.StartAt)
        {
            e.EndAt = e.StartAt.AddDays(1);
        }

        e.TimeZone = zone;
        e.RecurrenceRule = string.IsNullOrWhiteSpace(c.RecurrenceRule) ? null : c.RecurrenceRule.Trim().ToUpperInvariant();
        if (e.ExceptionDates.Length > 0 && seriesBefore.Rule is not null && RecurrenceRule.Parse(e.RecurrenceRule) is { } newRule
            && (e.StartAt != seriesBefore.Start || !CalendarLimits.SeriesZone(zone, e.AllDay).Equals(seriesBefore.Zone)))
        {
            // Left at the old time of day, they matched nothing: deleted meetings came back, and changed ones stood there twice (BUG-721).
            e.ExceptionDates = [.. Recurrence.CarryExceptions(e.ExceptionDates, seriesBefore.Start, seriesBefore.Zone, e.StartAt, newRule, CalendarLimits.SeriesZone(zone, e.AllDay))];
        }

        e.ReminderMinutes = c.ReminderMinutes;
        e.Color = c.Color;
        e.ShowAs = c.ShowAs ?? ShowAs.Busy;
        e.Private = c.Private;
        // Moved: nobody has answered the new time yet (RFC 5546 3.2.2.1); the list went on saying "accepted" (BUG-732).
        var moved = detailsBefore is { } was && (was.StartAt, was.EndAt, was.AllDay, was.RecurrenceRule) != (e.StartAt, e.EndAt, e.AllDay, e.RecurrenceRule);
        if (from is { } part)
        {
            // The guests of the series are this meeting's: they are told of the change, or that they no longer come (BUG-1027).
            before = Calendars.People(part.Series.Attendees);
            moved = (part.At, part.At + (part.Series.EndAt - part.Series.StartAt), part.Series.AllDay) != (e.StartAt, e.EndAt, e.AllDay);
        }

        List<AttendeeDto> Invited(List<AttendeeDto> now) => guests
            .Select(a => moved ? a : a with { Response = now.FirstOrDefault(b => b.Address.Equals(a.Address, StringComparison.OrdinalIgnoreCase))?.Response ?? a.Response }).ToList();
        var people = Invited(before);
        // Invitations (or updates) to the guests; a guest removed from the list gets a cancellation. Outlook "Send updates only to
        // added or deleted attendees": when only the guest list changed, the others are not mailed again.
        var onlyGuestsChanged = c.UpdateOnlyChanged && detailsBefore == (e.Summary, e.Location, e.Description, e.StartAt, e.EndAt, e.AllDay, e.RecurrenceRule);
        bool Told(AttendeeDto p) => !onlyGuestsChanged || before.All(b => !b.Address.Equals(p.Address, StringComparison.OrdinalIgnoreCase));
        var removed = before.Where(b => people.All(p => !p.Address.Equals(b.Address, StringComparison.OrdinalIgnoreCase))).ToList();
        if (from is null) // one meeting of a series: asked before it left the series
        {
            await calendars.RequireAllowanceAsync(user, ct, people.Where(Told), removed);
        }

        if (c.Id is null)
        {
            e.Attendees = JsonSerializer.Serialize(people, Calendars.Json);
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        if (c.Id is not null)
        {
            people = await Calendars.ChangePeopleAsync(db, e, Invited, ct);
        }

        // Rooms among the guests are booked (they accept or decline at once) and get no mail.
        var (answered, roomAddresses) = await rooms.BookAsync(e, people, ct);
        if (roomAddresses.Count > 0)
        {
            people = await Calendars.ChangePeopleAsync(db, e, now => Calendars.WithRooms(now, answered, roomAddresses), ct);
        }

        var invited = people.Where(p => !roomAddresses.Contains(p.Address) && Told(p)).ToList();
        var removedAddresses = removed.Select(x => x.Address).ToList();
        var removedRooms = await db.Rooms.AsNoTracking().Where(r => removedAddresses.Contains(r.Email)).Select(r => r.Email).ToListAsync(ct);
        if (from is { } whole)
        {
            await calendars.TellOfOneAsync(user, whole.Series, e, invited, removed.Where(b => !removedRooms.Contains(b.Address)).ToList(), ct);
            return Calendars.Dto(e, e.StartAt, e.EndAt);
        }

        await calendars.SendAsync(user, e, "REQUEST", invited, ct);
        await calendars.SendAsync(user, e, "CANCEL", removed.Where(b => !removedRooms.Contains(b.Address)).ToList(), ct);
        if (c.Id is not null && e.RecurrenceRule is not null)
        {
            var added = people.Where(p => !roomAddresses.Contains(p.Address) && before.All(b => !b.Address.Equals(p.Address, StringComparison.OrdinalIgnoreCase))).ToList();
            await calendars.ChangeSplitGuestsAsync(user, e, before.Count > 0, added, removed.Where(b => !removedRooms.Contains(b.Address)).ToList(), ct);
        }

        return Calendars.Dto(e, e.StartAt, e.EndAt);
    }
}

/// <param name="Decline">A guest's meeting: the organizer is told they do not come (BUG-730), before it is deleted.</param>
public sealed record DeleteEventCommand(Guid Id, DateTimeOffset? Occurrence, Guid? Owner = null, bool Decline = false) : IRequest<bool>;

public sealed class DeleteEventHandler(BlueMailDbContext db, ICurrentUser me, Calendars calendars, RoomBooker rooms, Invites invites, Mail.MailboxOpener opener) : IRequestHandler<DeleteEventCommand, bool>
{
    public async Task<bool> Handle(DeleteEventCommand c, CancellationToken ct)
    {
        var owner = await CalendarPermissions.ResolveAsync(db, me, c.Owner, CalendarPermissions.Edit, ct);
        var e = await db.CalendarItems.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == owner && !(owner != me.UserId && x.Private), ct)
                ?? throw AppException.NotFound("event_not_found");
        if (owner != me.UserId && Calendars.People(e.Attendees).Count > 0)
        {
            throw AppException.BadRequest("shared_calendar_no_guests");
        }

        if (c.Decline && owner == me.UserId && !e.IsOrganizer && e.MyResponse is not null && e.OrganizerEmail is not null && e.Status != "CANCELLED")
        {
            var one = e.RecurrenceRule is null ? null : c.Occurrence?.ToUniversalTime();
            if (one is null || !e.ExceptionDates.Contains(one.Value))
            {
                await invites.DeclineDeletedAsync(await opener.OpenAsync(null, ct), e, one, ct);
            }
        }

        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == owner, ct);
        if (c.Occurrence is { } at && e.RecurrenceRule is not null)
        {
            // One occurrence of a series: an EXDATE (RFC 5545 3.8.5.1); guests are told that this one is cancelled. A guest's own copy keeps the
            // organizer's version: raised here, the organizer's next change looked old and was ignored (BUG-718).
            if (e.IsOrganizer)
            {
                await calendars.RequireAllowanceAsync(user, ct, Calendars.People(e.Attendees));
            }

            if (!await Calendars.ExcludeAsync(db, e, at, ct, mine: e.IsOrganizer))
            {
                return true; // already deleted
            }

            await rooms.ReleaseAsync(e.Id, at, ct);
            if (e.IsOrganizer)
            {
                await calendars.TellOfOneAsync(user, e, Calendars.OneOf(e, at), [], Calendars.People(e.Attendees), ct);
            }

            return true;
        }

        // "The whole series" is also its meetings that were changed on their own: they stayed, and their guests still came (BUG-719).
        var splits = e.RecurrenceRule is null ? [] : (await calendars.SplitsAsync(e, ct)).Select(s => s.Item).ToList();
        if (owner != me.UserId)
        {
            // The same bounds for a delegate as when they delete such a meeting itself.
            splits.RemoveAll(s => s.Private);
            if (splits.Any(s => Calendars.People(s.Attendees).Count > 0))
            {
                throw AppException.BadRequest("shared_calendar_no_guests");
            }
        }

        var now = DateTimeOffset.UtcNow;
        var cancelled = e.IsOrganizer ? splits.Where(s => s.EndAt > now && s.Status != "CANCELLED").Prepend(e).ToList() : [];
        await calendars.RequireAllowanceAsync(user, ct, [.. cancelled.Select(x => Calendars.People(x.Attendees))]);
        foreach (var x in splits.Prepend(e))
        {
            x.DeletedAt = now;
        }

        await db.SaveChangesAsync(ct);
        foreach (var x in splits.Prepend(e))
        {
            await rooms.ReleaseAsync(x.Id, null, ct);
        }

        foreach (var x in cancelled)
        {
            await Calendars.RaiseSequenceAsync(db, x, ct);
            await calendars.SendAsync(user, x, "CANCEL", Calendars.People(x.Attendees), ct);
        }

        return true;
    }
}

/// <summary>Calendar storage helpers and the iMIP mail an organizer sends (RFC 6047).</summary>
public sealed class Calendars(BlueMailDbContext db, SystemMail mail, BmSettings settings, StackExchange.Redis.IConnectionMultiplexer valkey,
    Sending.TenantSendingLimit allowance, Admin.Directory.GroupPosting groups, ILogger<Calendars> log)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static List<AttendeeDto> People(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<AttendeeDto>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Changes the guest list as it is now, and again when someone else changed it meanwhile: answers arrive at the same moment, each
    /// wrote the whole list back, and only the last one was kept (BUG-543). Written at once, past the context's pending changes.
    /// </summary>
    public static async Task<List<AttendeeDto>> ChangePeopleAsync(BlueMailDbContext db, CalendarItem item, Func<List<AttendeeDto>, List<AttendeeDto>> change, CancellationToken ct)
    {
        while (true)
        {
            var row = db.CalendarItems.IgnoreQueryFilters().Where(x => x.Id == item.Id);
            var now = await row.Select(x => x.Attendees).FirstOrDefaultAsync(ct) ?? item.Attendees;
            var before = People(now);
            var people = change([.. before]);
            var json = now;
            if (!people.SequenceEqual(before))
            {
                json = JsonSerializer.Serialize(people, Json);
                if (await row.Where(x => x.Attendees == now)
                        .ExecuteUpdateAsync(x => x.SetProperty(i => i.Attendees, json).SetProperty(i => i.UpdatedAt, DateTimeOffset.UtcNow), ct) == 0
                    && await row.AnyAsync(ct))
                {
                    continue;
                }
            }

            var tracked = db.Entry(item).Property(x => x.Attendees);
            (tracked.CurrentValue, tracked.OriginalValue, tracked.IsModified) = (json, json, false);
            return people;
        }
    }

    /// <summary>The guests as they are now, the rooms among them with what booking them gave.</summary>
    public static List<AttendeeDto> WithRooms(List<AttendeeDto> now, List<AttendeeDto> answered, HashSet<string> rooms) =>
        [.. now.Select(p => rooms.Contains(p.Address) ? answered.FirstOrDefault(a => a.Address.Equals(p.Address, StringComparison.OrdinalIgnoreCase)) ?? p : p)];

    /// <summary>
    /// Takes one time out of a series; false when it was out already. Added in the database: two occurrences deleted at once each
    /// wrote the list back without the other, and one meeting returned (BUG-544).
    /// </summary>
    /// <param name="mine">A series of my own gets a new version; a guest's copy keeps its organizer's.</param>
    public static async Task<bool> ExcludeAsync(BlueMailDbContext db, CalendarItem series, DateTimeOffset occurrence, CancellationToken ct, bool mine = true)
    {
        var at = occurrence.ToUniversalTime();
        var step = mine ? 1 : 0;
        // With the read after it: the number mailed is the one of this change, not of the next.
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var n = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE cal.events SET exception_dates = array_append(exception_dates, {at}), sequence = sequence + {step}, updated_at = now()
            WHERE id = {series.Id} AND deleted_at IS NULL AND NOT ({at} = ANY(exception_dates))
            """, ct);
        await db.Entry(series).ReloadAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        return n > 0;
    }

    /// <summary>
    /// The next number of a meeting (iCalendar SEQUENCE), raised and stored in the database at once: no two changes have the same, and
    /// a mail that fails later, which clears the change tracker, does not lose it.
    /// </summary>
    public static async Task RaiseSequenceAsync(BlueMailDbContext db, CalendarItem item, CancellationToken ct)
    {
        var next = await db.Database.SqlQuery<int>($"UPDATE cal.events SET sequence = sequence + 1, updated_at = now() WHERE id = {item.Id} RETURNING sequence AS value").ToListAsync(ct);
        if (next.Count > 0)
        {
            var sequence = db.Entry(item).Property(x => x.Sequence);
            (sequence.CurrentValue, sequence.OriginalValue, sequence.IsModified) = (next[0], next[0], false);
        }
    }

    public static EventOccurrenceDto Dto(CalendarItem e, DateTimeOffset start, DateTimeOffset end) => new(
        e.Id, e.Uid, e.Summary, e.Location, e.Description, start, end, e.AllDay, e.TimeZone, e.RecurrenceRule, e.RecurrenceRule is not null, e.IsOrganizer,
        e.OrganizerEmail, e.OrganizerName, People(e.Attendees), e.MyResponse, e.Status, e.ReminderMinutes, e.Color, e.ShowAs, e.Private,
        SeriesStart: e.RecurrenceRule is null ? null : e.StartAt);

    /// <summary>A private event as others see it: its time and show-as only (the title is written by the client).</summary>
    public static EventOccurrenceDto Masked(EventOccurrenceDto d) => d with
    {
        Summary = "", Location = null, Description = null, Attendees = [], OrganizerEmail = null, OrganizerName = null, MyResponse = null, Color = null,
        // The meeting's UID let someone who sees only the time forge a copy of it (BUG-414, BUG-416).
        Uid = "",
    };

    public static CalendarEvent ToEvent(CalendarItem e, string method, IReadOnlyList<AttendeeDto> attendees) => new(
        method, e.Uid, e.Sequence, e.Summary, e.Location, e.Description, e.StartAt, e.EndAt, e.AllDay, e.TimeZone, e.RecurrenceRule, null,
        e.OrganizerEmail is null ? null : new CalendarPerson(e.OrganizerName, e.OrganizerEmail, null, null),
        attendees.Select(a => new CalendarPerson(a.Name, a.Address, a.Response, null)).ToList(), e.Status)
    {
        ExceptionDates = e.ExceptionDates,
        ShowAs = e.ShowAs,
        Private = e.Private,
    };

    /// <summary>
    /// Refuses a change whose guests cannot be told today, before any of it is saved: a new event was there once more at every try, a
    /// deleted meeting was gone and its guests still came. One list for each mail that follows; rooms get none.
    /// </summary>
    public async Task RequireAllowanceAsync(User organizer, CancellationToken ct, params IEnumerable<AttendeeDto>[] mails)
    {
        var lists = mails.Select(m => m.Select(p => p.Address).ToList()).ToList();
        var all = lists.SelectMany(a => a).Distinct().ToList();
        if (all.Count == 0)
        {
            return;
        }

        var rooms = await db.Rooms.IgnoreQueryFilters().Where(r => r.TenantId == organizer.TenantId && r.DeletedAt == null && all.Contains(r.Email)).Select(r => r.Email).ToListAsync(ct);
        var recipients = 0;
        foreach (var people in lists.Select(l => l.Except(rooms, StringComparer.OrdinalIgnoreCase).ToList()))
        {
            recipients += people.Count + await groups.CountOutsideMembersAsync(people, ct);
        }

        if (recipients > 0 && await allowance.WouldExceedAsync(organizer.TenantId, organizer.Id, recipients, ct) is { } limited)
        {
            throw new AppException(limited, System.Net.HttpStatusCode.TooManyRequests);
        }
    }

    /// <summary>Sends <paramref name="method"/> (REQUEST or CANCEL) to each of <paramref name="to"/>, one message each.</summary>
    public async Task SendAsync(User organizer, CalendarItem e, string method, IReadOnlyList<AttendeeDto> to, CancellationToken ct)
    {
        if (to.Count == 0)
        {
            return;
        }

        var all = People(e.Attendees);
        var zone = CalendarLimits.Zone(e.TimeZone);
        var now = DateTimeOffset.UtcNow;
        // One meeting of a series goes out as that (RECURRENCE-ID), so it changes in the guest's calendar; as a meeting of its own it was
        // gone from there until they answered, and they got a second mail about the series without it (BUG-1027).
        var written = ToEvent(e, method, method == "CANCEL" ? to : all);
        if (await SeriesOfAsync(e, ct) is { } of)
        {
            written = written with { Uid = of.Series.Uid, RecurrenceAt = of.At, RecurrenceIsDate = of.Series.AllDay };
        }

        // A series says which of its meetings are other than the rule, to the guests of those: for the rest the time is left out.
        var apart = method == "REQUEST" && e.RecurrenceRule is not null ? await ChangedAsync(e, ct) : [];
        string IcsFor(AttendeeDto a)
        {
            var theirs = apart.Where(s => People(s.Item.Attendees).Any(p => p.Address.Equals(a.Address, StringComparison.OrdinalIgnoreCase))).ToList();
            return ICalendar.Organizer(method, theirs.Count == 0 ? written : written with
            {
                ExceptionDates = [.. e.ExceptionDates.Except(theirs.Select(s => s.At))],
                Overrides = [.. theirs.Select(s => ToEvent(s.Item, method, People(s.Item.Attendees)) with { Uid = e.Uid, RecurrenceAt = s.At, RecurrenceIsDate = e.AllDay })],
            }, zone, now);
        }

        var culture = CultureInfo.GetCultureInfo(organizer.Locale ?? "en");
        var local = TimeZoneInfo.ConvertTime(e.StartAt, CalendarLimits.Zone(organizer.TimeZone ?? e.TimeZone));
        var args = new Dictionary<string, object?>
        {
            ["summary"] = e.Summary,
            ["name"] = organizer.DisplayName,
            ["when"] = (e.AllDay ? e.StartAt : local).ForMail(e.AllDay ? "D" : "f", culture),
            ["where"] = e.Location ?? "",
        };
        var key = method == "CANCEL" ? "calendar.cancel" : "calendar.invite";
        var domain = organizer.PrimaryEmail[(organizer.PrimaryEmail.LastIndexOf('@') + 1)..];
        // The event is saved by now: a closed browser tab, or one guest whose mailbox fails, must not leave the guests after it without
        // their invitation (BUG-504).
        ct = CancellationToken.None;
        var failed = new List<Sending.DsnRecipient>();
        byte[]? returned = null; // the notice shows the headers of the first message that failed
        foreach (var a in to)
        {
            var bytes = new MessageBuilder
            {
                From = new MailboxAddress(organizer.DisplayName, organizer.PrimaryEmail),
                To = [new MailboxAddress(a.Name, a.Address)],
                Subject = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get(key + ".subject", culture), culture, args),
                MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
                Date = now,
                TextBody = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get(key + ".body", culture), culture, args)
                           + (method == "CANCEL" || string.IsNullOrWhiteSpace(e.Location) ? "" // an empty "Where:" says nothing (BUG-1026)
                               : JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("calendar.invite.where", culture), culture, args))
                           + (e.Description is null ? "" : "\r\n" + e.Description + "\r\n"),
                Calendar = (method, IcsFor(a)),
            }.ToBytes();
            try
            {
                var signed = await mail.SignAsync(organizer.TenantId, domain, bytes, ct);
                if (await mail.TrySendAsync(organizer.TenantId, organizer.Id, organizer.PrimaryEmail, a.Address, signed, notification: false, organizer.Locale, null, ct) is { } refused)
                {
                    returned ??= bytes;
                    failed.Add(new Sending.DsnRecipient(a.Address, Sending.DsnAction.Failed, refused.Split(' ')[1], settings.MailHostname, refused, now));
                }
            }
            catch (AppException ex)
            {
                // The day's limit, asked before the change was saved, reached since then or by what was not known yet.
                log.LogWarning("Meeting mail {Method} of event {Event} to one guest not sent: {Limit}", method, e.Id, ex.Code);
                returned ??= bytes;
                failed.Add(new Sending.DsnRecipient(a.Address, Sending.DsnAction.Failed, "4.5.3", settings.MailHostname, "452 4.5.3 The day's sending limit is reached", now));
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Meeting mail {Method} of event {Event} to one guest failed", method, e.Id);
                db.ChangeTracker.Clear();
                returned ??= bytes;
                failed.Add(new Sending.DsnRecipient(a.Address, Sending.DsnAction.Failed, "4.3.0", settings.MailHostname, "451 4.3.0 The mailbox could not take the message", now));
            }
        }

        if (failed.Count > 0)
        {
            var id = $"dsn-f-{Guid.NewGuid():N}@{settings.MailHostname}";
            var notice = Sending.DsnBuilder.Build(settings.MailHostname, organizer.PrimaryEmail, organizer.Locale, e.Summary, null, Sending.DsnBuilder.HeadersOf(returned!), failed, now, id, now);
            await mail.SendAsync(organizer.TenantId, null, "", organizer.PrimaryEmail, notice, notification: true, organizer.Locale, id, ct);
        }
    }

    /// <summary>The invitation the user answered goes into their calendar (or is updated there); "no" hides it.</summary>
    public async Task SaveAnsweredAsync(Guid tenantId, Guid userId, CalendarEvent e, string response, CancellationToken ct)
    {
        if (e.Start is null)
        {
            return;
        }

        // One meeting of a series is kept beside the series, under a UID of its own (BUG-550).
        CalendarItem? series = null;
        var uid = e.Uid;
        if (OfOneOccurrence(e))
        {
            if (e.RecurrenceAt is not { } occurrence)
            {
                return; // which one cannot be read: the series is not touched for it
            }

            series = await FindAsync(tenantId, userId, e.Uid, ct);
            if (series is not null && (series.IsOrganizer || !string.Equals(series.OrganizerEmail, e.Organizer?.Address, StringComparison.OrdinalIgnoreCase)))
            {
                throw AppException.BadRequest("invite_not_from_organizer");
            }

            uid = Invites.SplitUid(e.Uid, occurrence);
        }

        var item = await FindAsync(tenantId, userId, uid, ct);
        if (item is null)
        {
            if (!await CalendarLimits.HasRoomAsync(db, userId, ct))
            {
                if (response != "DECLINED")
                {
                    throw AppException.BadRequest("too_many_events");
                }

                // A "no" adds nothing one needs to see: the organizer still gets it (BUG-737). One meeting of a series leaves the series.
                if (series is not null)
                {
                    await SaveOccurrenceAsync(series, e.RecurrenceAt, ct);
                }

                return;
            }

            // Reminded as of a meeting one makes: an accepted invitation came without, and the person was never reminded of it (BUG-723).
            var settings = series is not null ? null : await db.UserSettings.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId && s.UserId == userId)
                .Select(s => s.Settings).FirstOrDefaultAsync(ct);
            item = new CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, Uid = uid,
                ReminderMinutes = series is not null ? series.ReminderMinutes : Me.MailSettings.Parse(settings).DefaultReminderMinutes,
            };
            db.CalendarItems.Add(item);
        }
        else if (item.IsOrganizer)
        {
            return; // my own event
        }
        else if (!string.Equals(item.OrganizerEmail, e.Organizer?.Address, StringComparison.OrdinalIgnoreCase) || e.Sequence < item.Sequence)
        {
            // Another organizer's (or an older) version of a meeting already in the calendar: answering it took the meeting over,
            // time, place and organizer, for whoever knew its UID (BUG-391).
            throw AppException.BadRequest("invite_not_from_organizer");
        }

        await ApplyAsync(item, e, ct);
        item.MyResponse = response;
        // Outlook: a tentative answer shows the time as tentative; otherwise as the organizer meant it.
        item.ShowAs = response == "TENTATIVE" ? ShowAs.Tentative : e.ShowAs ?? ShowAs.Busy;
        await SaveOccurrenceAsync(series, e.RecurrenceAt, ct);
        await ApplyOverridesAsync(item, e, answered: true, ct);
    }

    /// <summary>
    /// The meetings a series was sent with that are moved, changed or cancelled, each as if a mail of its own had said so (BUG-713). An
    /// answer to the series is the answer to those of them that have none of their own.
    /// </summary>
    private async Task ApplyOverridesAsync(CalendarItem series, CalendarEvent e, bool answered, CancellationToken ct)
    {
        foreach (var o in e.Overrides)
        {
            await ApplyToOccurrenceAsync(series.TenantId, series.UserId, o with
            {
                Method = o.Status == "CANCELLED" ? "CANCEL" : "REQUEST", Organizer = e.Organizer, Attendees = o.Attendees.Count > 0 ? o.Attendees : e.Attendees,
            }, series.OrganizerEmail ?? "", opened: false, ct);
            if (o.RecurrenceAt is { } at && await FindAsync(series.TenantId, series.UserId, Invites.SplitUid(e.Uid, at), ct) is { IsOrganizer: false } split
                && split.MyResponse != series.MyResponse && (answered || split.MyResponse != "NEEDS-ACTION")
                && !await db.InviteResponses.IgnoreQueryFilters().AnyAsync(r => r.TenantId == series.TenantId && r.Uid == split.Uid
                    && db.Mailboxes.IgnoreQueryFilters().Any(m => m.Id == r.MailboxId && m.OwnerId == series.UserId), ct))
            {
                split.MyResponse = series.MyResponse;
                split.ShowAs = series.ShowAs;
                await db.SaveChangesAsync(ct);
            }
        }
    }

    /// <summary>Whether a mail is about one meeting of a series (RECURRENCE-ID), not about the series.</summary>
    private static bool OfOneOccurrence(CalendarEvent e) => e.RecurrenceId is not null || e.RecurrenceAt is not null;

    private Task<CalendarItem?> FindAsync(Guid tenantId, Guid userId, string uid, CancellationToken ct) =>
        db.CalendarItems.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.TenantId == tenantId && x.UserId == userId && x.Uid == uid && x.DeletedAt == null, ct);

    /// <summary>Saves the meeting kept beside its series and takes that time out of the guest's copy of the series: both or neither.</summary>
    private async Task SaveOccurrenceAsync(CalendarItem? series, DateTimeOffset? occurrence, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.SaveChangesAsync(ct);
        if (series?.RecurrenceRule is not null && occurrence is { } at)
        {
            await ExcludeAsync(db, series, at, ct, mine: false);
        }

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
    }

    /// <summary>
    /// Guests added to a series come to its meetings changed on their own too, and removed ones no longer do: the series they were sent
    /// leaves those times out, so nobody told them (BUG-726). Meetings that are over or cancelled stay as they were.
    /// </summary>
    public async Task ChangeSplitGuestsAsync(User organizer, CalendarItem series, bool hadGuests, List<AttendeeDto> added, List<AttendeeDto> removed, CancellationToken ct)
    {
        if (added.Count == 0 && removed.Count == 0)
        {
            return;
        }

        static bool Has(List<AttendeeDto> list, AttendeeDto p) => list.Any(x => x.Address.Equals(p.Address, StringComparison.OrdinalIgnoreCase));
        var now = DateTimeOffset.UtcNow;
        foreach (var (split, _) in await SplitsAsync(series, ct))
        {
            var had = People(split.Attendees);
            if (split.EndAt <= now || split.Status == "CANCELLED" || (hadGuests && had.Count == 0))
            {
                continue; // the last: made a meeting without guests on purpose
            }

            var invite = added.Where(p => !Has(had, p)).Select(p => p with { Response = "NEEDS-ACTION" }).ToList();
            var cancel = removed.Where(p => Has(had, p)).ToList();
            if (invite.Count == 0 && cancel.Count == 0)
            {
                continue;
            }

            await RaiseSequenceAsync(db, split, ct);
            await ChangePeopleAsync(db, split, list => [.. list.Where(p => !Has(cancel, p)), .. invite.Where(p => !Has(list, p))], ct);
            await SendAsync(organizer, split, "REQUEST", invite, ct);
            await SendAsync(organizer, split, "CANCEL", cancel, ct);
        }
    }

    /// <summary>The meetings kept beside a series of this person: their times in the series, by the UID they were given.</summary>
    public async Task<List<(CalendarItem Item, DateTimeOffset At)>> SplitsAsync(CalendarItem series, CancellationToken ct)
    {
        var prefix = series.Uid + "-";
        var items = await db.CalendarItems.IgnoreQueryFilters()
            .Where(x => x.TenantId == series.TenantId && x.UserId == series.UserId && x.DeletedAt == null && x.IsOrganizer == series.IsOrganizer && x.Uid.StartsWith(prefix)
                        && x.OrganizerEmail == series.OrganizerEmail).ToListAsync(ct);
        return [.. items.Select(x => (x, DateTimeOffset.TryParseExact(x.Uid[prefix.Length..], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : (DateTimeOffset?)null)).Where(x => x.Item2 is not null).Select(x => (x.x, x.Item2!.Value))];
    }

    /// <summary>One meeting of a series as it stands there, for a mail about it; not stored.</summary>
    public static CalendarItem OneOf(CalendarItem series, DateTimeOffset at) => new()
    {
        Id = series.Id, TenantId = series.TenantId, UserId = series.UserId, Uid = Invites.SplitUid(series.Uid, at), Sequence = series.Sequence, IsOrganizer = series.IsOrganizer,
        OrganizerEmail = series.OrganizerEmail, OrganizerName = series.OrganizerName, Summary = series.Summary, Location = series.Location, Description = series.Description,
        StartAt = at.ToUniversalTime(), EndAt = at.ToUniversalTime() + (series.EndAt - series.StartAt), AllDay = series.AllDay, TimeZone = series.TimeZone,
        ShowAs = series.ShowAs, Private = series.Private, Status = series.Status, Attendees = series.Attendees,
    };

    /// <summary>
    /// Tells the guests of a series about its meeting <paramref name="one"/>, changed or cancelled for them: one mail each. Who has not
    /// answered the series gets the series again with that in it: their "yes" to the first invitation would bring the old time back.
    /// </summary>
    public async Task TellOfOneAsync(User organizer, CalendarItem series, CalendarItem one, List<AttendeeDto> invited, List<AttendeeDto> removed, CancellationToken ct)
    {
        var waiting = People(series.Attendees).Where(p => p.Response is null or "NEEDS-ACTION").Select(p => p.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await SendAsync(organizer, one, "REQUEST", invited.Where(p => !waiting.Contains(p.Address)).ToList(), ct);
        await SendAsync(organizer, one, "CANCEL", removed.Where(p => !waiting.Contains(p.Address)).ToList(), ct);
        await SendAsync(organizer, series, "REQUEST", invited.Concat(removed).Where(p => waiting.Contains(p.Address)).ToList(), ct);
    }

    /// <summary>The series a meeting kept beside it belongs to (deleted or not), and its time there.</summary>
    private async Task<(CalendarItem Series, DateTimeOffset At)?> SeriesOfAsync(CalendarItem e, CancellationToken ct)
    {
        if (e.RecurrenceRule is not null || Invites.SplitOf(e.Uid) is not { } split)
        {
            return null;
        }

        var series = await db.CalendarItems.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == e.TenantId && x.UserId == e.UserId && x.Uid == split.Uid && x.IsOrganizer == e.IsOrganizer && x.OrganizerEmail == e.OrganizerEmail && x.RecurrenceRule != null)
            .OrderBy(x => x.DeletedAt != null).FirstOrDefaultAsync(ct);
        return series is null ? null : (series, split.At);
    }

    /// <summary>
    /// The meetings changed on their own that are still times of the series: the newest ones, as many as a reader takes. Moving the whole
    /// series leaves the others meetings beside it.
    /// </summary>
    private async Task<List<(CalendarItem Item, DateTimeOffset At)>> ChangedAsync(CalendarItem series, CancellationToken ct)
    {
        var zone = CalendarLimits.SeriesZone(series.TimeZone, series.AllDay);
        var rule = RecurrenceRule.Parse(series.RecurrenceRule);
        return [.. (await SplitsAsync(series, ct)).Where(s => s.Item.Status != "CANCELLED" && series.ExceptionDates.Contains(s.At)
                && Recurrence.Expand(series.StartAt, series.EndAt - series.StartAt, rule, zone, s.At, s.At.AddTicks(1), []).Contains(s.At))
            .OrderByDescending(s => s.At).Take(ICalendar.MaxOverrides)];
    }

    /// <summary>
    /// Mail about one meeting of a series (BUG-550). The organizer's cancellation takes that time out of the guest's copy, a change keeps
    /// it as a meeting of its own; a guest's answer counts for that meeting where the organizer has it apart, never for the series.
    /// </summary>
    private async Task ApplyToOccurrenceAsync(Guid tenantId, Guid userId, CalendarEvent e, string sender, bool opened, CancellationToken ct)
    {
        if (e.RecurrenceAt?.ToUniversalTime() is not { } occurrence)
        {
            return;
        }

        var series = await FindAsync(tenantId, userId, e.Uid, ct);
        var item = await FindAsync(tenantId, userId, Invites.SplitUid(e.Uid, occurrence), ct);
        if (e.Method is "REPLY" or "COUNTER")
        {
            if (item is { IsOrganizer: true })
            {
                await TakeAnswerAsync(item, e, sender, opened, ct);
            }

            return;
        }

        if ((item ?? series) is not { IsOrganizer: false } known || !sender.Equals(known.OrganizerEmail, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (e.Method == "CANCEL" && item is not null)
        {
            if (e.Sequence >= item.Sequence)
            {
                item.Status = "CANCELLED";
                await db.SaveChangesAsync(ct);
            }
        }
        else if (e.Method == "CANCEL" && series is not null && HasOccurrence(series, occurrence))
        {
            await ExcludeAsync(db, series, occurrence, ct, mine: false);
        }
        else if (e.Method == "REQUEST" && e.Start is not null && (e.Organizer?.Address ?? "").Equals(known.OrganizerEmail, StringComparison.OrdinalIgnoreCase))
        {
            if (item is not null)
            {
                if (e.Sequence > item.Sequence)
                {
                    await ApplyAsync(item, e, ct);
                    await db.SaveChangesAsync(ct);
                }
            }
            else if (series is not null && HasOccurrence(series, occurrence) && await CalendarLimits.HasRoomAsync(db, userId, ct))
            {
                item = new CalendarItem
                {
                    Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, Uid = Invites.SplitUid(e.Uid, occurrence), MyResponse = series.MyResponse,
                    ReminderMinutes = series.ReminderMinutes, Color = series.Color, ShowAs = series.ShowAs,
                    StartAt = occurrence, EndAt = occurrence + (series.EndAt - series.StartAt), AllDay = series.AllDay, // as it was: whether it moved
                };
                await ApplyAsync(item, e, ct);
                db.CalendarItems.Add(item);
                await SaveOccurrenceAsync(series, occurrence, ct);
            }
        }
    }

    private static bool HasOccurrence(CalendarItem series, DateTimeOffset at) =>
        series.RecurrenceRule is not null && Recurrence.Expand(series.StartAt, series.EndAt - series.StartAt, RecurrenceRule.Parse(series.RecurrenceRule),
            CalendarLimits.SeriesZone(series.TimeZone, series.AllDay), at, at.AddTicks(1), series.ExceptionDates).Contains(at);

    /// <summary>A guest's answer in the organizer's list, for the address that sent it only.</summary>
    /// <summary>
    /// A guest's answer goes into the guest list. Answers are taken when they arrive; an old "yes" opened again later replaced the "no"
    /// that came after it, or stood for a time the meeting had moved from since (BUG-731).
    /// </summary>
    private Task TakeAnswerAsync(CalendarItem item, CalendarEvent e, string sender, bool opened, CancellationToken ct) =>
        opened && e.Sequence < item.Sequence ? Task.CompletedTask : ChangePeopleAsync(db, item, people =>
        {
            foreach (var r in e.Attendees.Where(r => r.PartStat is "ACCEPTED" or "TENTATIVE" or "DECLINED"
                                                     && r.Address.Equals(sender, StringComparison.OrdinalIgnoreCase)))
            {
                var i = people.FindIndex(p => p.Address.Equals(r.Address, StringComparison.OrdinalIgnoreCase));
                if (i >= 0 && !(opened && people[i].Response is "ACCEPTED" or "TENTATIVE" or "DECLINED"))
                {
                    people[i] = people[i] with { Response = r.PartStat! };
                }
            }

            return people;
        }, ct);

    /// <summary>
    /// iTIP REFRESH (RFC 5546 3.2.6): a guest asks the organizer for the meeting as it stands. My meeting goes again as REQUEST
    /// (CANCEL when it was cancelled or deleted), to that guest only and only when they are invited: nobody else learns anything from it.
    /// </summary>
    public async Task<bool> AnswerRefreshAsync(Guid tenantId, Guid userId, CalendarEvent e, CancellationToken ct)
    {
        if (e.Method != "REFRESH" || e.Attendees.FirstOrDefault() is not { } asker)
        {
            return false;
        }

        // A deleted meeting still answers, with its cancellation (the newest copy of that UID).
        var item = await db.CalendarItems.IgnoreQueryFilters().Where(x => x.TenantId == tenantId && x.UserId == userId && x.Uid == e.Uid && x.IsOrganizer)
            .OrderBy(x => x.DeletedAt != null).ThenByDescending(x => x.DeletedAt).FirstOrDefaultAsync(ct);
        var guest = item is null ? null : People(item.Attendees).FirstOrDefault(p => p.Address.Equals(asker.Address, StringComparison.OrdinalIgnoreCase));
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        if (item is null || guest is null || user is null)
        {
            return false;
        }

        // The guest's every REFRESH was answered, each answer against the organisation's daily sending limit: one guest used it up
        // (BUG-339). One answer per version of the meeting a guest asks for in RefreshInterval; a change or a cancellation answers again.
        var method = item.Status == "CANCELLED" || item.DeletedAt is not null ? "CANCEL" : "REQUEST";
        var key = $"bm:refresh:{item.Id:N}:{item.Sequence}:{method}:{guest.Address.ToLowerInvariant()}";
        if (!await valkey.GetDatabase().StringSetAsync(key, "1", RefreshInterval, StackExchange.Redis.When.NotExists))
        {
            return false;
        }

        await SendAsync(user, item, method, [guest], ct);
        return true;
    }

    /// <summary>How long one guest's REFRESH of one version of a meeting is answered only once (BUG-339).</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// The organizer's copy follows a guest's REPLY; a CANCEL marks an attendee's copy cancelled. A guest answers only for
    /// themselves (the attendee whose address sent the mail), and only the organizer's address cancels or changes a meeting:
    /// every guest knows the UID (BUG-184).
    /// </summary>
    /// <param name="opened">The mail is shown, not delivered: a guest's answer in it counts only while none is known (BUG-731).</param>
    public async Task ApplyFromMailAsync(Guid tenantId, Guid userId, CalendarEvent e, string? sender, CancellationToken ct, bool opened = false)
    {
        if (string.IsNullOrWhiteSpace(sender))
        {
            return;
        }

        if (OfOneOccurrence(e))
        {
            await ApplyToOccurrenceAsync(tenantId, userId, e, sender, opened, ct);
            return;
        }

        var item = await FindAsync(tenantId, userId, e.Uid, ct);
        if (item is null)
        {
            return;
        }

        if (e.Method is "REPLY" or "COUNTER" && item.IsOrganizer)
        {
            await TakeAnswerAsync(item, e, sender, opened, ct);
        }
        else if (!item.IsOrganizer && !sender.Equals(item.OrganizerEmail, StringComparison.OrdinalIgnoreCase))
        {
            // Not from the organizer: nothing to take from it.
        }
        else if (e.Method == "CANCEL" && !item.IsOrganizer && e.Sequence >= item.Sequence)
        {
            item.Status = "CANCELLED";
            foreach (var (split, _) in await SplitsAsync(item, ct))
            {
                split.Status = "CANCELLED"; // the meetings of the series that were moved go with it
            }

            await db.SaveChangesAsync(ct);
        }
        else if (e.Method == "REQUEST" && !item.IsOrganizer && e.Sequence > item.Sequence
                 && (e.Organizer?.Address ?? "").Equals(item.OrganizerEmail, StringComparison.OrdinalIgnoreCase))
        {
            await ApplyAsync(item, e, ct); // an update of an event I already answered
            await db.SaveChangesAsync(ct);
            await ApplyOverridesAsync(item, e, answered: false, ct);
        }
    }

    private async Task ApplyAsync(CalendarItem item, CalendarEvent e, CancellationToken ct)
    {
        var (start, rule, removedBefore) = (item.StartAt, item.RecurrenceRule, item.ExceptionDates);
        var before = (item.StartAt, item.EndAt, item.AllDay, item.RecurrenceRule);
        Apply(item, e);
        if (OfOneOccurrence(e))
        {
            item.RecurrenceRule = null;
            item.ExceptionDates = [];
        }

        // Moved: the "yes" was for the old time, and the organizer lists this guest as not having answered (BUG-732); the calendar went
        // on saying "you are going", so nobody saw that an answer was missing (BUG-733). A "no" stays one.
        if (item.MyResponse is "ACCEPTED" or "TENTATIVE" && before != (item.StartAt, item.EndAt, item.AllDay, item.RecurrenceRule))
        {
            item.MyResponse = "NEEDS-ACTION";
        }

        if (OfOneOccurrence(e))
        {
            return;
        }

        if (item.RecurrenceRule is not null)
        {
            // A new version of a series does not say which of its meetings were moved or cancelled before: those times stay out (BUG-550).
            var apart = (await SplitsAsync(item, ct)).Select(s => s.At);
            item.ExceptionDates = [.. item.ExceptionDates.Concat(apart).Concat(start == item.StartAt && rule == item.RecurrenceRule ? removedBefore : []).Distinct()];
        }
    }

    private static void Apply(CalendarItem item, CalendarEvent e)
    {
        item.Sequence = e.Sequence;
        item.Summary = string.IsNullOrWhiteSpace(e.Summary) ? "(?)" : e.Summary;
        item.Location = e.Location;
        item.Description = e.Description;
        item.StartAt = e.Start!.Value.ToUniversalTime();
        item.EndAt = (e.End ?? e.Start.Value).ToUniversalTime();
        item.AllDay = e.AllDay;
        item.TimeZone = e.TimeZone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(e.TimeZone, out var z) ? z.Id : "UTC";
        item.RecurrenceRule = RecurrenceRule.Parse(e.RecurrenceRule) is null ? null : e.RecurrenceRule!.ToUpperInvariant();
        item.ExceptionDates = [.. e.ExceptionDates.Select(x => x.ToUniversalTime())];
        item.OrganizerEmail = e.Organizer?.Address;
        item.OrganizerName = e.Organizer?.Name;
        item.IsOrganizer = false;
        item.Attendees = JsonSerializer.Serialize(e.Attendees.Select(a => new AttendeeDto(a.Name, a.Address.ToLowerInvariant(), a.PartStat)).ToList(), Json);
        item.Status = e.Method == "CANCEL" || e.Status == "CANCELLED" ? "CANCELLED" : "CONFIRMED";
        item.Private |= e.Private; // what the guest hid stays hidden from those who see their calendar
        if (item.MyResponse != "TENTATIVE")
        {
            item.ShowAs = e.ShowAs ?? item.ShowAs;
        }
    }
}

// ---------- free/busy ----------

public sealed record BusyInterval(DateTimeOffset Start, DateTimeOffset End);

/// <summary>
/// Busy times of one address; <see cref="Known"/> is false for addresses outside the organisation and for people without a mailbox here
/// (nothing is shown): their calendar is elsewhere, and "free all day" was not known (BUG-744).
/// </summary>
public sealed record FreeBusyDto(string Address, bool Known, IReadOnlyList<BusyInterval> Busy);

/// <summary>
/// Outlook's Scheduling Assistant: when people of the same organisation are busy (PROMPT: shared calendars). Only
/// times are returned, never titles, places or guests; tentative answers count as busy, declined and cancelled events do not.
/// </summary>
public sealed record FreeBusyQuery(IReadOnlyList<string> Addresses, DateTimeOffset From, DateTimeOffset To) : IRequest<IReadOnlyList<FreeBusyDto>>;

public sealed class FreeBusyValidator : AbstractValidator<FreeBusyQuery>
{
    public const int MaxAddresses = 20;
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(31);

    public FreeBusyValidator()
    {
        RuleFor(x => x.Addresses).NotEmpty().Must(a => a.Count <= MaxAddresses).WithErrorCode("too_many_attendees");
        RuleFor(x => x).Must(q => q.To > q.From && q.To - q.From <= MaxWindow).WithErrorCode("calendar_window");
    }
}

public sealed class FreeBusyHandler(BlueMailDbContext db) : IRequestHandler<FreeBusyQuery, IReadOnlyList<FreeBusyDto>>
{
    public async Task<IReadOnlyList<FreeBusyDto>> Handle(FreeBusyQuery q, CancellationToken ct)
    {
        var from = q.From.ToUniversalTime();
        var to = q.To.ToUniversalTime();
        var wanted = q.Addresses.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().ToLowerInvariant()).Distinct().ToList();
        // Same tenant only (the query filter scopes Users to the caller's tenant), and only who uses BlueMail.
        var users = await db.Users.AsNoTracking().Where(u => wanted.Contains(u.PrimaryEmail) && u.DeletedAt == null
                && db.Mailboxes.Any(m => m.OwnerId == u.Id && m.DeletedAt == null && m.LockedAt == null))
            .Select(u => new { u.Id, Email = u.PrimaryEmail }).ToListAsync(ct);
        // An alias is that person too, not an address outside the organisation (BUG-688).
        users.AddRange(await (from a in db.UserAliases.AsNoTracking()
                              join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                              where wanted.Contains(a.Email) && a.DeletedAt == null && u.DeletedAt == null
                                  && db.Mailboxes.Any(m => m.OwnerId == u.Id && m.DeletedAt == null && m.LockedAt == null)
                              select new { u.Id, a.Email }).ToListAsync(ct));
        var ids = users.Select(u => u.Id).Distinct().ToList();
        var items = await db.CalendarItems.AsNoTracking()
            .Where(e => ids.Contains(e.UserId) && e.Status != "CANCELLED" && e.MyResponse != "DECLINED" && !ShowAs.Available.Contains(e.ShowAs) && e.StartAt < to
                        && (e.RecurrenceRule != null || e.EndAt > from))
            .OrderBy(e => e.StartAt).ThenBy(e => e.Id).Take(10_000).ToListAsync(ct);
        // Rooms of the organisation: busy when booked (Room Finder).
        var rooms = await db.Rooms.AsNoTracking().Where(r => wanted.Contains(r.Email) && !r.Disabled).Select(r => new { r.Id, r.Email }).ToListAsync(ct);
        var roomIds = rooms.Select(r => r.Id).ToList();
        var bookings = roomIds.Count == 0 ? []
            : await db.RoomBookings.AsNoTracking().Where(b => roomIds.Contains(b.RoomId) && b.StartAt < to && b.EndAt > from).OrderBy(b => b.StartAt).ThenBy(b => b.Id).Take(10_000).ToListAsync(ct);
        var result = new List<FreeBusyDto>();
        foreach (var address in wanted)
        {
            if (rooms.FirstOrDefault(r => r.Email == address) is { } room)
            {
                result.Add(new FreeBusyDto(address, true, Merge(bookings.Where(b => b.RoomId == room.Id).Select(b => new BusyInterval(b.StartAt, b.EndAt)))));
                continue;
            }

            var user = users.FirstOrDefault(u => u.Email == address);
            if (user is null)
            {
                result.Add(new FreeBusyDto(address, false, []));
                continue;
            }

            var busy = new List<BusyInterval>();
            // A share of one request's expansion work per person: one calendar cannot take the others' (BUG-310).
            var budget = new ExpansionBudget(ExpansionBudget.PerRequest / wanted.Count);
            foreach (var e in items.Where(i => i.UserId == user.Id))
            {
                var duration = e.EndAt - e.StartAt;
                foreach (var start in Recurrence.Expand(e.StartAt, duration, RecurrenceRule.Parse(e.RecurrenceRule), CalendarLimits.SeriesZone(e.TimeZone, e.AllDay), from, to, e.ExceptionDates, budget))
                {
                    busy.Add(new BusyInterval(start, start + duration));
                }
            }

            result.Add(new FreeBusyDto(address, true, Merge(busy)));
        }

        return result;
    }

    /// <summary>Sorted, overlapping or touching intervals joined (so nothing about single events shows).</summary>
    public static IReadOnlyList<BusyInterval> Merge(IEnumerable<BusyInterval> intervals)
    {
        var merged = new List<BusyInterval>();
        foreach (var i in intervals.OrderBy(x => x.Start))
        {
            if (merged.Count > 0 && i.Start <= merged[^1].End)
            {
                if (i.End > merged[^1].End)
                {
                    merged[^1] = merged[^1] with { End = i.End };
                }
            }
            else
            {
                merged.Add(i);
            }
        }

        return merged;
    }
}
