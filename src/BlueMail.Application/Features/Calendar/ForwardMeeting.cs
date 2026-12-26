using System.Globalization;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Mail;
using BlueMail.Application.Features.Rules;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Mime;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Calendar;

/// <summary>
/// Outlook "Forward" on a meeting. The organizer forwarding adds the people as guests. A guest forwarding sends them the
/// invitation (the organizer stays the organizer) and tells the organizer ("Meeting Forward Notification"); when the
/// organizer is in the same organisation, the new people are added to the organizer's guest list so their answers count.
/// </summary>
public sealed record ForwardEventCommand(Guid Id, IReadOnlyList<string> Addresses) : IRequest<EventOccurrenceDto>;

public sealed class ForwardEventValidator : AbstractValidator<ForwardEventCommand>
{
    public ForwardEventValidator()
    {
        RuleFor(x => x.Addresses).NotEmpty().Must(a => a.Count <= 20).WithErrorCode("too_many_attendees");
        RuleForEach(x => x.Addresses).Must(a => Domain.Common.EmailAddress.TryParse(a, out _)).WithErrorCode("invalid_address");
    }
}

public sealed class ForwardEventHandler(BlueMailDbContext db, ICurrentUser me, Calendars calendars, RoomBooker rooms, SystemMail mail, BmSettings settings)
    : IRequestHandler<ForwardEventCommand, EventOccurrenceDto>
{
    public async Task<EventOccurrenceDto> Handle(ForwardEventCommand c, CancellationToken ct)
    {
        var e = await db.CalendarItems.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("event_not_found");
        if (e.Status == "CANCELLED")
        {
            throw AppException.BadRequest("event_cancelled");
        }

        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == me.UserId, ct);
        var people = Calendars.People(e.Attendees);
        var hadGuests = people.Count > 0;
        var mine = await MailboxIdentity.PersonalAddressesAsync(db, user, ct);
        var known = people.Select(p => p.Address).Concat(mine).Append(e.OrganizerEmail ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = c.Addresses.Select(a => a.Trim().ToLowerInvariant()).Distinct().Where(a => !known.Contains(a))
            .Select(a => new AttendeeDto(null, a, "NEEDS-ACTION")).ToList();
        if (added.Count == 0)
        {
            return Calendars.Dto(e, e.StartAt, e.EndAt);
        }

        if (people.Count + added.Count > CalendarLimits.MaxAttendees)
        {
            throw AppException.BadRequest("too_many_attendees");
        }

        // A guest forwarding also writes to the organizer.
        await calendars.RequireAllowanceAsync(user, ct, added, e.IsOrganizer || e.OrganizerEmail is null ? [] : [new AttendeeDto(null, e.OrganizerEmail, null)]);
        List<AttendeeDto> WithAdded(List<AttendeeDto> now) =>
            [.. now, .. added.Where(a => now.All(p => !p.Address.Equals(a.Address, StringComparison.OrdinalIgnoreCase)))];
        people = await Calendars.ChangePeopleAsync(db, e, WithAdded, ct);
        if (e.IsOrganizer)
        {
            // Like adding guests: rooms answer at once, the others get the invitation.
            var (answered, roomAddresses) = await rooms.BookAsync(e, people, ct);
            if (roomAddresses.Count > 0)
            {
                await Calendars.ChangePeopleAsync(db, e, now => Calendars.WithRooms(now, answered, roomAddresses), ct);
            }

            var invited = added.Where(a => !roomAddresses.Contains(a.Address)).ToList();
            await calendars.SendAsync(user, e, "REQUEST", invited, ct);
            if (e.RecurrenceRule is not null)
            {
                await calendars.ChangeSplitGuestsAsync(user, e, hadGuests, invited, [], ct);
            }

            return Calendars.Dto(e, e.StartAt, e.EndAt);
        }

        await calendars.SendAsync(user, e, "REQUEST", added, ct);
        await NotifyOrganizerAsync(user, mine, e, added, ct);
        return Calendars.Dto(e, e.StartAt, e.EndAt);
    }

    private async Task NotifyOrganizerAsync(Domain.Identity.User user, IReadOnlySet<string> mine, Domain.Calendar.CalendarItem e, List<AttendeeDto> added, CancellationToken ct)
    {
        if (e.OrganizerEmail is not { } organizer)
        {
            return;
        }

        // Same organisation: the organizer's event lists the new guests, so their answers are taken.
        var organizerId = await db.Users.Where(u => u.PrimaryEmail == organizer && u.DeletedAt == null).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        if (organizerId is { } oid)
        {
            var theirs = await db.CalendarItems.FirstOrDefaultAsync(x => x.UserId == oid && x.Uid == e.Uid && x.IsOrganizer, ct);
            var list = theirs is null ? [] : Calendars.People(theirs.Attendees);
            // Only a guest on the organizer's own list adds people to it, and never to a private meeting: a copy under the same UID is
            // made by anyone who mails themselves an invitation, and the added address then got the whole meeting by REFRESH (BUG-414).
            // Invited by an alias counts as well: the people a guest brought stayed unknown to the organizer (BUG-688).
            if (theirs is { Private: false } && list.Any(p => mine.Contains(p.Address)))
            {
                await Calendars.ChangePeopleAsync(db, theirs, now =>
                    [.. now.Concat(added.Where(a => now.All(p => !p.Address.Equals(a.Address, StringComparison.OrdinalIgnoreCase)))).Take(CalendarLimits.MaxAttendees)], ct);
            }
        }

        var organizerLocale = await db.Users.Where(u => u.Id == organizerId).Select(u => u.Locale).FirstOrDefaultAsync(ct);
        var culture = CultureInfo.GetCultureInfo(organizerLocale ?? user.Locale ?? "en");
        var args = new Dictionary<string, object?>
        {
            ["name"] = string.IsNullOrWhiteSpace(user.DisplayName) ? user.PrimaryEmail : user.DisplayName,
            ["summary"] = e.Summary,
            ["people"] = string.Join(", ", added.Select(a => a.Address)),
        };
        var bytes = new MessageBuilder
        {
            From = new MailboxAddress(user.DisplayName, user.PrimaryEmail),
            To = [new MailboxAddress(e.OrganizerName, organizer)],
            Subject = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("calendar.forwarded.subject", culture), culture, args),
            MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            Date = DateTimeOffset.UtcNow,
            TextBody = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("calendar.forwarded.body", culture), culture, args),
        }.ToBytes();
        var domain = user.PrimaryEmail[(user.PrimaryEmail.LastIndexOf('@') + 1)..];
        var signed = await mail.SignAsync(user.TenantId, domain, bytes, ct);
        if (await mail.TrySendAsync(user.TenantId, user.Id, user.PrimaryEmail, organizer, signed, notification: false, user.Locale, null, ct) is { } refused)
        {
            // The new guests have their invitations; the person who added them hears that the organizer does not know.
            var now = DateTimeOffset.UtcNow;
            var id = $"dsn-f-{Guid.NewGuid():N}@{settings.MailHostname}";
            var notice = Sending.DsnBuilder.Build(settings.MailHostname, user.PrimaryEmail, user.Locale, e.Summary, null, Sending.DsnBuilder.HeadersOf(bytes),
                [new Sending.DsnRecipient(organizer, Sending.DsnAction.Failed, refused.Split(' ')[1], settings.MailHostname, refused, now)], now, id, now);
            await mail.SendAsync(user.TenantId, null, "", user.PrimaryEmail, notice, notification: true, user.Locale, id, ct);
        }
    }
}
