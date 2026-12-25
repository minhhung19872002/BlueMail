namespace BlueMail.Application.Features.Calendar;

/// <summary>
/// The zones of one calendar object. A TZID the system knows is that zone; a name of the sender's own ("Customized Time Zone") is
/// matched to a system zone by its VTIMEZONE, so that summer time and repeating events come right (BUG-716).
/// </summary>
internal sealed class CalendarZones(TimeZoneInfo? readerZone)
{
    private sealed record Observance(TimeSpan Offset, string Since, int Month);

    /// <summary>One zone for each rule of summer time in use; those with the same offsets differ in the months of the change.</summary>
    private static readonly string[] SummerTimeZones =
    [
        "Europe/London", "Europe/Berlin", "Europe/Athens", "America/New_York", "America/Chicago", "America/Denver", "America/Los_Angeles", "America/Anchorage",
        "America/Halifax", "America/St_Johns", "Atlantic/Azores", "Australia/Sydney", "Australia/Adelaide", "Pacific/Auckland", "America/Santiago",
        "Asia/Jerusalem", "Asia/Beirut", "Africa/Cairo", "Europe/Chisinau", "America/Havana", "Australia/Lord_Howe", "Pacific/Norfolk",
    ];

    private static readonly string[] PartHourZones =
    [
        "Asia/Kolkata", "Asia/Kathmandu", "Asia/Yangon", "Asia/Tehran", "Asia/Kabul", "Australia/Darwin", "Australia/Eucla", "Pacific/Marquesas",
    ];

    /// <summary>The year whose changes are compared: the rules in force now.</summary>
    private const int Year = 2026;

    private readonly Dictionary<string, (Observance? Standard, Observance? Daylight)> _own = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeZoneInfo?> _found = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One STANDARD or DAYLIGHT part of a VTIMEZONE; of several (a zone's history) the latest counts.</summary>
    public void Add(string tzid, bool daylight, TimeSpan offset, string since, string? rule)
    {
        var part = new Observance(offset, since, MonthOf(since, rule));
        var known = _own.GetValueOrDefault(Clean(tzid));
        if ((daylight ? known.Daylight : known.Standard) is not { } old || string.CompareOrdinal(since, old.Since) > 0)
        {
            _own[Clean(tzid)] = daylight ? (known.Standard, part) : (part, known.Daylight);
        }
    }

    /// <summary>The name to keep with an event: of the system's zone where one is found, else as written.</summary>
    public string? NameOf(string? tzid) => tzid is not null && TimeZoneInfo.TryFindSystemTimeZoneById(Clean(tzid), out _) ? Clean(tzid) : Find(tzid)?.Id ?? tzid;

    public TimeSpan OffsetAt(string? tzid, DateTime local) =>
        Find(tzid) is { } zone ? zone.GetUtcOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified))
        : _own.GetValueOrDefault(Clean(tzid!)).Standard?.Offset ?? TimeSpan.Zero;

    /// <summary>Null only for a VTIMEZONE like no zone of the system.</summary>
    private TimeZoneInfo? Find(string? tzid)
    {
        if (string.IsNullOrWhiteSpace(tzid))
        {
            return readerZone ?? TimeZoneInfo.Utc; // a floating time is meant where it is read (BUG-717)
        }

        var id = Clean(tzid);
        if (!_found.TryGetValue(id, out var zone))
        {
            _found[id] = zone = TimeZoneInfo.TryFindSystemTimeZoneById(id, out var system) ? system
                : _own.TryGetValue(id, out var own) ? Match(own.Standard, own.Daylight)
                : readerZone ?? TimeZoneInfo.Utc; // a name without its VTIMEZONE says nothing
        }

        return zone;
    }

    private static TimeZoneInfo? Match(Observance? standard, Observance? daylight)
    {
        if (standard is null || daylight is null || standard.Offset == daylight.Offset)
        {
            return (standard ?? daylight) is { } only ? Fixed(only.Offset) : null;
        }

        return SummerTimeZones.Select(id => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : null)
            .FirstOrDefault(z => z is not null && Changes(z, daylight.Month, standard.Offset, daylight.Offset) && Changes(z, standard.Month, daylight.Offset, standard.Offset));
    }

    private static bool Changes(TimeZoneInfo zone, int month, TimeSpan before, TimeSpan after)
    {
        if (month == 0)
        {
            return false;
        }

        var first = new DateTime(Year, month, 1, 0, 0, 0, DateTimeKind.Utc);
        return zone.GetUtcOffset(first.AddDays(-1)) == before && zone.GetUtcOffset(first.AddMonths(1).AddDays(1)) == after;
    }

    private static TimeZoneInfo? Fixed(TimeSpan offset)
    {
        if (offset == TimeSpan.Zero)
        {
            return TimeZoneInfo.Utc;
        }

        if (offset.Minutes == 0)
        {
            // POSIX signs: Etc/GMT-7 is seven hours ahead of UTC.
            var id = "Etc/GMT" + (offset > TimeSpan.Zero ? "-" : "+") + Math.Abs(offset.Hours).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return TimeZoneInfo.TryFindSystemTimeZoneById(id, out var whole) ? whole : null;
        }

        return PartHourZones.Select(id => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : null)
            .FirstOrDefault(z => z is not null && z.GetUtcOffset(new DateTime(Year, 1, 15, 0, 0, 0, DateTimeKind.Utc)) == offset
                                 && z.GetUtcOffset(new DateTime(Year, 7, 15, 0, 0, 0, DateTimeKind.Utc)) == offset);
    }

    private static int MonthOf(string since, string? rule)
    {
        var by = rule?.Split(';').FirstOrDefault(p => p.StartsWith("BYMONTH=", StringComparison.OrdinalIgnoreCase))?[8..] ?? (since.Length >= 6 ? since[4..6] : "");
        return int.TryParse(by, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var m) && m is >= 1 and <= 12 ? m : 0;
    }

    private static string Clean(string tzid) => tzid.Trim().TrimStart('/');
}
