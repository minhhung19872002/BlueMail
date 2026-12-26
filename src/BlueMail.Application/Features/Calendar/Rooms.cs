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
        await db.Rooms.AsNoTracking().Where(r => q.IncludeDisabled || !r.Disabled).OrderBy(r => EF.Functions.Collate(r.Name, NameOrder.Collation)).Take(1000)
            .Select(r => new RoomDto(r.Id, r.Name, r.Email, r.Capacity, r.Location, r.Disabled)).ToListAsync(ct);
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

    /// <summary>
    /// Books the rooms of long series on as time goes by: a series is booked a year ahead when it is saved, and after that year the room
    /// was free for anyone (BUG-586). Only rooms the series still holds; a time someone else has meanwhile stays theirs.
    /// </summary>
    public async Task<(int Added, List<(Guid Event, Exception Error)> Failed)> ExtendAsync(CancellationToken ct)
    {
        var soon = DateTimeOffset.UtcNow + Horizon - TimeSpan.FromDays(1);
        var held = await (from b in db.RoomBookings.IgnoreQueryFilters()
                          join e in db.CalendarItems.IgnoreQueryFilters() on b.EventId equals e.Id
                          join r in db.Rooms.IgnoreQueryFilters() on b.RoomId equals r.Id
                          where e.RecurrenceRule != null && e.DeletedAt == null && e.Status != "CANCELLED" && r.DeletedAt == null && !r.Disabled
                          group b by new { b.EventId, b.RoomId } into g
                          select new { g.Key.EventId, g.Key.RoomId, Last = g.Max(x => x.StartAt) }).Where(x => x.Last < soon).ToListAsync(ct);
        var added = 0;
        var failed = new List<(Guid, Exception)>();
        foreach (var h in held)
        {
            try
            {
                if (await db.CalendarItems.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == h.EventId && x.DeletedAt == null, ct) is not { RecurrenceRule: not null } e)
                {
                    continue;
                }

                foreach (var (start, end) in Occurrences(e).Where(t => t.Start > h.Last))
                {
                    var (from, to) = (start.ToUniversalTime(), end.ToUniversalTime());
                    // Nothing for a series that let the room go meanwhile (deleted, room taken off, times changed).
                    added += await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO cal.room_bookings (id, tenant_id, room_id, event_id, start_at, end_at, created_at, updated_at)
                        SELECT {Guid.NewGuid()}, {e.TenantId}, {h.RoomId}, {e.Id}, {from}, {to}, now(), now()
                        WHERE EXISTS (SELECT 1 FROM cal.room_bookings b JOIN cal.events v ON v.id = b.event_id
                                      WHERE b.event_id = {e.Id} AND b.room_id = {h.RoomId} AND v.deleted_at IS NULL AND v.recurrence_rule = {e.RecurrenceRule}
                                        AND v.start_at = {e.StartAt.ToUniversalTime()})
                        ON CONFLICT DO NOTHING
                        """, ct);
                }
            }
            catch (Exception x) when (x is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed.Add((h.EventId, x));
            }
        }

        return (added, failed);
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
        return Recurrence.Expand(e.StartAt, duration, RecurrenceRule.Parse(e.RecurrenceRule), CalendarLimits.SeriesZone(e.TimeZone, e.AllDay), now, now + Horizon, e.ExceptionDates)
            .Take(MaxOccurrences).Select(s => (s, s + duration)).ToList();
    }

    // All times of the event for this room in one transaction: the room's earlier bookings for the event are replaced, or,
    // when one time is taken, the room declines and holds nothing for the event.
    private async Task<bool> TryBookAsync(CalendarItem e, Room room, List<(DateTimeOffset Start, DateTimeOffset End)> times, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var rows = times.Select(t => new RoomBooking { TenantId = e.TenantId, RoomId = room.Id, EventId = e.Id, StartAt = t.Start.ToUniversalTime(), EndAt = t.End.ToUniversalTime() }).ToList();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                // Bookings of one room take turns (BUG-102): the EXCLUDE constraint checks after inserting into its index, so two
                // bookings of one slot at the same moment would wait on each other and Postgres would answer with a deadlock.
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM cal.rooms WHERE id = {room.Id} FOR UPDATE", ct);
                await db.RoomBookings.Where(b => b.EventId == e.Id && b.RoomId == room.Id).ExecuteDeleteAsync(ct);
                db.RoomBookings.AddRange(rows);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            }
            catch (Exception ex) when (SqlState(ex) is Npgsql.PostgresErrorCodes.ExclusionViolation or Npgsql.PostgresErrorCodes.DeadlockDetected)
            {
                foreach (var row in rows)
                {
                    db.Entry(row).State = EntityState.Detached;
                }

                await tx.RollbackAsync(ct);
                if (SqlState(ex) == Npgsql.PostgresErrorCodes.ExclusionViolation)
                {
                    break;
                }

                // A deadlock with something else that locks the room (an update of the room at the same moment): try again.
                if (attempt == 3)
                {
                    throw;
                }

                await Task.Delay(Random.Shared.Next(5, 25 * attempt), ct);
            }
        }

        // Taken: the room holds no other time for this event either (it may have had the old ones).
        await db.RoomBookings.Where(b => b.EventId == e.Id && b.RoomId == room.Id).ExecuteDeleteAsync(ct);
        return false;
    }

    /// <summary>The Postgres error code under EF's wrappers (DbUpdateException, the retry strategy's InvalidOperationException).</summary>
    private static string? SqlState(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is Npgsql.PostgresException pg)
            {
                return pg.SqlState;
            }
        }

        return null;
    }
}
