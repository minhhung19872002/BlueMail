using BlueMail.Domain.Common;

namespace BlueMail.Domain.Calendar;

/// <summary>
/// A meeting room (Exchange "room mailbox", Outlook Room Finder): it has an address on one of the tenant's domains but no
/// mailbox; inviting it to a meeting books it when it is free.
/// </summary>
public class Room : TenantEntity
{
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public int? Capacity { get; set; }
    public string? Location { get; set; }

    /// <summary>Out of use: not offered and not booked.</summary>
    public bool Disabled { get; set; }

    /// <summary>The BlueID resource account (kind ROOM) this room belongs to (contract 1.19 sections 8.6, 13).</summary>
    public string? BlueIdSub { get; set; }
}

/// <summary>
/// One booked time of a room for an event (one row per occurrence of a series). The database refuses two bookings of
/// the same room that overlap (exclusion constraint), so a room is never given twice, also when booked at the same moment.
/// </summary>
public class RoomBooking : TenantEntity
{
    public Guid RoomId { get; set; }

    /// <summary>The organizer's calendar item.</summary>
    public Guid EventId { get; set; }

    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset EndAt { get; set; }
}
