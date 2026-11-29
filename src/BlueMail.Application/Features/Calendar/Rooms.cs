using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Users;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Calendar;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Calendar;

public sealed record RoomDto(Guid Id, string Name, string Email, int? Capacity, string? Location, bool Disabled);

/// <summary>Outlook "Room Finder" / "Add Rooms": the organisation's rooms (admins also see the ones out of use).</summary>
public sealed record ListRoomsQuery(bool IncludeDisabled = false) : IRequest<IReadOnlyList<RoomDto>>;

public sealed class ListRoomsHandler(BlueMailDbContext db) : IRequestHandler<ListRoomsQuery, IReadOnlyList<RoomDto>>
{
    public async Task<IReadOnlyList<RoomDto>> Handle(ListRoomsQuery q, CancellationToken ct) =>
        await db.Rooms.AsNoTracking().Where(r => q.IncludeDisabled || !r.Disabled).OrderBy(r => r.Name).Take(1000)
            .Select(r => new RoomDto(r.Id, r.Name, r.Email, r.Capacity, r.Location, r.Disabled)).ToListAsync(ct);
}

public sealed record SaveRoomCommand(Guid? Id, string Name, string Email, int? Capacity, string? Location, bool Disabled) : IRequest<Guid>;

public sealed class SaveRoomValidator : AbstractValidator<SaveRoomCommand>
{
    public SaveRoomValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithErrorCode(ValidationCodes.Required).MaximumLength(200).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Location).MaximumLength(300).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Capacity).InclusiveBetween(1, 10_000).When(x => x.Capacity is not null).WithErrorCode("invalid_option");
    }
}

public sealed class SaveRoomHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<SaveRoomCommand, Guid>
{
    public async Task<Guid> Handle(SaveRoomCommand c, CancellationToken ct)
    {
        Room r;
        if (c.Id is { } id)
        {
            r = await db.Rooms.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw AppException.NotFound("room_not_found");
        }
        else
        {
            // A room address is an address of the organisation like any other: not one a user, group or mailbox has.
            var email = await AddressRules.FreeOwnedAddressAsync(db, me.TenantId, c.Email, ct);
            r = db.Rooms.Add(new Room { TenantId = me.TenantId, Email = email }).Entity;
        }

        r.Name = c.Name.Trim();
        r.Capacity = c.Capacity;
        r.Location = string.IsNullOrWhiteSpace(c.Location) ? null : c.Location.Trim();
        r.Disabled = c.Disabled;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            throw AppException.Conflict("email_taken");
        }

        await audit.WriteAsync(new AuditEntry("room.save", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "room", r.Id.ToString(),
            NewValueJson: JsonSerializer.Serialize(c)), ct);
        return r.Id;
    }
}

public sealed record DeleteRoomCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteRoomHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<DeleteRoomCommand, Unit>
{
    public async Task<Unit> Handle(DeleteRoomCommand c, CancellationToken ct)
    {
        var n = await db.Rooms.Where(r => r.Id == c.Id).ExecuteUpdateAsync(r => r.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
        if (n == 0)
        {
            throw AppException.NotFound("room_not_found");
        }

        await db.RoomBookings.Where(b => b.RoomId == c.Id).ExecuteDeleteAsync(ct);
        await audit.WriteAsync(new AuditEntry("room.delete", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "room", c.Id.ToString()), ct);
        return Unit.Value;
    }
}

/// <summary>
/// Books the rooms invited to an organizer's event (Exchange resource booking): a free room accepts, a room already booked
/// at one of the times declines. Series are booked for their occurrences in the coming year.
/// </summary>
public sealed class RoomBooker(BlueMailDbContext db)
{
    public static readonly TimeSpan Horizon = TimeSpan.FromDays(365);
    public const int MaxOccurrences = 500;

    /// <summary>The attendees with the rooms' answers, and the rooms' addresses (they get no invitation mail).</summary>
    public async Task<(List<AttendeeDto> People, HashSet<string> Rooms)> BookAsync(CalendarItem e, List<AttendeeDto> people, CancellationToken ct)
    {
        var addresses = people.Select(p => p.Address).ToList();
        var rooms = await db.Rooms.AsNoTracking().Where(r => r.TenantId == e.TenantId && !r.Disabled && addresses.Contains(r.Email)).ToListAsync(ct);
        var roomAddresses = rooms.Select(r => r.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Rooms no longer invited (or out of use) let their times go.
        var keep = rooms.Select(r => r.Id).ToList();
        await db.RoomBookings.Where(b => b.EventId == e.Id && !keep.Contains(b.RoomId)).ExecuteDeleteAsync(ct);
        if (rooms.Count == 0)
        {
            return (people, roomAddresses);
        }

        var times = Occurrences(e);
        var answers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var room in rooms)
        {
            answers[room.Email] = await TryBookAsync(e, room, times, ct) ? "ACCEPTED" : "DECLINED";
        }

        return (people.Select(p => answers.TryGetValue(p.Address, out var a) ? p with { Name = p.Name ?? rooms.First(r => r.Email == p.Address).Name, Response = a } : p).ToList(),
            roomAddresses);
    }

    /// <summary>The event's rooms give its times back (deleted or cancelled), or one occurrence (an EXDATE).</summary>
    public Task ReleaseAsync(Guid eventId, DateTimeOffset? occurrence, CancellationToken ct) =>
        occurrence is { } at
            ? db.RoomBookings.Where(b => b.EventId == eventId && b.StartAt == at.ToUniversalTime()).ExecuteDeleteAsync(ct)
            : db.RoomBookings.Where(b => b.EventId == eventId).ExecuteDeleteAsync(ct);

    private static List<(DateTimeOffset Start, DateTimeOffset End)> Occurrences(CalendarItem e)
    {
        var duration = e.EndAt - e.StartAt;
        if (e.RecurrenceRule is null)
        {
            return [(e.StartAt, e.EndAt)];
        }

        var now = DateTimeOffset.UtcNow;
        return Recurrence.Expand(e.StartAt, duration, RecurrenceRule.Parse(e.RecurrenceRule), CalendarLimits.Zone(e.TimeZone), now, now + Horizon, e.ExceptionDates)
            .Take(MaxOccurrences).Select(s => (s, s + duration)).ToList();
    }

    // All times of the event for this room in one transaction: the room's earlier bookings for the event are replaced, or,
    // when one time is taken, the room declines and holds nothing for the event.
    private async Task<bool> TryBookAsync(CalendarItem e, Room room, List<(DateTimeOffset Start, DateTimeOffset End)> times, CancellationToken ct)
    {
        var rows = times.Select(t => new RoomBooking { TenantId = e.TenantId, RoomId = room.Id, EventId = e.Id, StartAt = t.Start.ToUniversalTime(), EndAt = t.End.ToUniversalTime() }).ToList();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.RoomBookings.Where(b => b.EventId == e.Id && b.RoomId == room.Id).ExecuteDeleteAsync(ct);
            db.RoomBookings.AddRange(rows);
            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.ExclusionViolation })
            {
                foreach (var row in rows)
                {
                    db.Entry(row).State = EntityState.Detached;
                }

                await tx.RollbackAsync(ct);
            }
        }

        // Taken: the room holds no other time for this event either (it may have had the old ones).
        await db.RoomBookings.Where(b => b.EventId == e.Id && b.RoomId == room.Id).ExecuteDeleteAsync(ct);
        return false;
    }
}
