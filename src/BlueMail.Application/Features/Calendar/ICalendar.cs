using System.Globalization;
using System.Text;
using BlueMail.Domain.Common;

namespace BlueMail.Application.Features.Calendar;

public sealed record CalendarPerson(string? Name, string Address, string? PartStat, string? Role);

/// <summary>One event of an iMIP message, as much as an invitation card and a reply need.</summary>
public sealed record CalendarEvent(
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
    string? RecurrenceRule,
    string? RecurrenceId,
    CalendarPerson? Organizer,
    IReadOnlyList<CalendarPerson> Attendees,
    string? Status)
{
    /// <summary>EXDATE values (RFC 5545 3.8.5.1).</summary>
    public IReadOnlyList<DateTimeOffset> ExceptionDates { get; init; } = [];

    /// <summary>Outlook "Show as" (X-MICROSOFT-CDO-BUSYSTATUS, else TRANSP:TRANSPARENT = FREE); null when not said.</summary>
    public string? ShowAs { get; init; }

    /// <summary>CLASS:PRIVATE or CONFIDENTIAL (RFC 5545 3.8.1.3).</summary>
    public bool Private { get; init; }

    /// <summary>RECURRENCE-ID as a time: the occurrence of a series this event is about (RFC 5545 3.8.4.4).</summary>
    public DateTimeOffset? RecurrenceAt { get; init; }

    /// <summary>For writing: the series is of whole days, so its RECURRENCE-ID is a date, whatever this meeting became.</summary>
    public bool RecurrenceIsDate { get; init; }

    /// <summary>The meetings of this series that the same calendar object moves, changes or cancels (each with its RECURRENCE-ID).</summary>
    public IReadOnlyList<CalendarEvent> Overrides { get; init; } = [];
}

public static class ShowAs
{
    public const string Free = "FREE", WorkingElsewhere = "WORKINGELSEWHERE", Tentative = "TENTATIVE", Busy = "BUSY", OutOfOffice = "OOF";
    public static readonly string[] All = [Free, WorkingElsewhere, Tentative, Busy, OutOfOffice];

    /// <summary>Time others may book: free and working elsewhere (as Outlook's Scheduling Assistant).</summary>
    public static readonly string[] Available = [Free, WorkingElsewhere];

    /// <summary>How an iCalendar event says it: Outlook's own property first, then TRANSP.</summary>
    public static string? Read(string? busyStatus, string? transp)
    {
        var b = busyStatus?.Trim().ToUpperInvariant();
        if (b is not null && All.Contains(b))
        {
            return b;
        }

        return transp?.Trim().ToUpperInvariant() switch { "TRANSPARENT" => Free, "OPAQUE" => Busy, _ => null };
    }
}

/// <summary>
/// iCalendar (RFC 5545) reading and the iTIP REPLY (RFC 5546 3.2.3) BlueMail sends for an invitation. Input is untrusted:
/// sizes are capped, unknown properties ignored, and a time zone that cannot be resolved falls back to the offset its
/// VTIMEZONE declares (or UTC).
/// </summary>
public static class ICalendar
{
    public const int MaxLength = 1024 * 1024;
    public const int MaxAttendees = 500;

    /// <summary>Changed meetings read with a series; each is looked up in the calendar.</summary>
    public const int MaxOverrides = 50;

    private sealed record Line(string Name, Dictionary<string, string> Params, string Value);

    /// <summary>
    /// The first event (the master, not an override) of a calendar object; null when there is none. Times that name no zone (RFC 5545
    /// 3.3.5 "floating") are the reader's own: <paramref name="readerZone"/>, UTC when not given.
    /// </summary>
    public static CalendarEvent? Parse(string text, TimeZoneInfo? readerZone = null)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return null;
        }

        text = text.Replace("\0", "", StringComparison.Ordinal); // PostgreSQL cannot store it (BUG-486)
        string method = "PUBLISH";
        var stack = new Stack<string>();
        var zones = new CalendarZones(readerZone);
        string? currentTzid = null;
        var observance = new Dictionary<string, string>(StringComparer.Ordinal);
        List<Line>? current = null;
        List<Line>? chosen = null;
        var overrides = new List<List<Line>>();
        foreach (var line in Unfold(text))
        {
            var l = ParseLine(line);
            if (l is null)
            {
                continue;
            }

            if (l.Name == "BEGIN")
            {
                var comp = l.Value.ToUpperInvariant();
                stack.Push(comp);
                if (comp is "STANDARD" or "DAYLIGHT")
                {
                    observance.Clear();
                }

                if (comp == "VEVENT" && stack.Count == 2)
                {
                    current = [];
                }

                continue;
            }

            if (l.Name == "END")
            {
                var comp = stack.Count > 0 ? stack.Pop() : "";
                if (comp == "VEVENT" && current is not null)
                {
                    // Prefer the master event; take an override only when there is nothing else.
                    if (chosen is null || (chosen.Any(x => x.Name == "RECURRENCE-ID") && current.All(x => x.Name != "RECURRENCE-ID")))
                    {
                        chosen = current;
                    }

                    if (overrides.Count < MaxOverrides && current.Any(x => x.Name == "RECURRENCE-ID"))
                    {
                        overrides.Add(current);
                    }

                    current = null;
                }
                else if (comp == "VTIMEZONE")
                {
                    currentTzid = null;
                }
                else if (comp is "STANDARD" or "DAYLIGHT" && currentTzid is not null && TryOffset(observance.GetValueOrDefault("TZOFFSETTO") ?? "", out var off))
                {
                    zones.Add(currentTzid, comp == "DAYLIGHT", off, observance.GetValueOrDefault("DTSTART") ?? "", observance.GetValueOrDefault("RRULE"));
                }

                continue;
            }

            var top = stack.Count > 0 ? stack.Peek() : "";
            if (top == "VCALENDAR" && l.Name == "METHOD")
            {
                method = l.Value.Trim().ToUpperInvariant();
            }
            else if (top == "VEVENT" && current is not null && stack.Count == 2 && current.Count < MaxAttendees + 100)
            {
                current.Add(l);
            }
            else if (top == "VTIMEZONE" && l.Name == "TZID")
            {
                currentTzid = l.Value.Trim();
            }
            else if (top is "STANDARD" or "DAYLIGHT" && l.Name is "TZOFFSETTO" or "DTSTART" or "RRULE")
            {
                observance.TryAdd(l.Name, l.Value.Trim());
            }
        }

        if (chosen is null || Build(chosen, method, zones) is not { } e)
        {
            return null;
        }

        // A series and its moved meetings come in one object (Google): only the series was read, and they stood at their old times (BUG-713).
        return chosen.Any(x => x.Name == "RECURRENCE-ID") ? e : e with
        {
            Overrides = [.. overrides.Select(o => Build(o, method, zones)).OfType<CalendarEvent>().Where(o => o.Uid == e.Uid && o.RecurrenceAt is not null)],
        };
    }

    private static CalendarEvent? Build(List<Line> chosen, string method, CalendarZones zones)
    {
        string? Prop(string name) => chosen.FirstOrDefault(x => x.Name == name)?.Value;
        Line? PropLine(string name) => chosen.FirstOrDefault(x => x.Name == name);
        var uid = Prop("UID");
        if (string.IsNullOrWhiteSpace(uid))
        {
            return null;
        }

        var startLine = PropLine("DTSTART");
        var start = startLine is null ? null : ParseTime(startLine, zones);
        var allDay = startLine is not null && IsDate(startLine);
        var endLine = PropLine("DTEND");
        DateTimeOffset? end = endLine is null ? null : ParseTime(endLine, zones);
        if (end is null && start is not null)
        {
            end = Prop("DURATION") is { } d && TryDuration(d, out var span) ? start + span : allDay ? start.Value.AddDays(1) : start;
        }

        // The zone a series repeats in: one the system knows, or "every Monday at 6" is counted in UTC, a day off (BUG-716).
        var tz = startLine is null || allDay || startLine.Value.Trim().EndsWith('Z') ? startLine?.Params.GetValueOrDefault("TZID")
            : zones.NameOf(startLine.Params.GetValueOrDefault("TZID"));
        var exdates = new List<DateTimeOffset>();
        foreach (var x in chosen.Where(x => x.Name == "EXDATE").Take(500))
        {
            foreach (var v in x.Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (ParseTime(x with { Value = v }, zones) is { } t)
                {
                    exdates.Add(t);
                }
            }
        }

        return new CalendarEvent(
            method,
            Cut(uid.Trim(), 255),
            int.TryParse(Prop("SEQUENCE"), NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ? seq : 0,
            Text(Prop("SUMMARY"), 500),
            Text(Prop("LOCATION"), 500),
            Text(Prop("DESCRIPTION"), 8000),
            start,
            end,
            allDay,
            tz,
            Prop("RRULE") is { } rr ? Cut(rr, 500) : null,
            // Written back raw when it is not a time we read: only a short value without line ends (BUG-398).
            Prop("RECURRENCE-ID") is { Length: <= 64 } rid && !rid.Any(char.IsControl) ? rid.Trim() : null,
            PropLine("ORGANIZER") is { } o ? Person(o) : null,
            chosen.Where(x => x.Name == "ATTENDEE").Take(MaxAttendees).Select(Person).Where(p => p.Address.Length > 0).ToList(),
            Prop("STATUS")?.Trim().ToUpperInvariant())
        {
            ExceptionDates = exdates,
            ShowAs = ShowAs.Read(Prop("X-MICROSOFT-CDO-BUSYSTATUS"), Prop("TRANSP")),
            Private = Prop("CLASS")?.Trim().ToUpperInvariant() is "PRIVATE" or "CONFIDENTIAL",
            RecurrenceAt = PropLine("RECURRENCE-ID") is { } rl ? ParseTime(rl, zones) : null,
        };
    }

    /// <summary>
    /// An iTIP REPLY (RFC 5546 3.2.3) from <paramref name="attendee"/> with <paramref name="partStat"/> (ACCEPTED,
    /// TENTATIVE or DECLINED). Times are written in UTC so no VTIMEZONE is needed.
    /// </summary>
    public static string Reply(CalendarEvent e, CalendarPerson attendee, string partStat, DateTimeOffset now, string? comment = null) =>
        FromAttendee("REPLY", e, attendee, partStat, e.Start, e.End, now, comment);

    /// <summary>
    /// Outlook "Propose new time": an iTIP COUNTER (RFC 5546 3.2.7) carrying the attendee's answer and the times they
    /// suggest; the organizer may accept it by sending an updated REQUEST.
    /// </summary>
    public static string Counter(CalendarEvent e, CalendarPerson attendee, string partStat, DateTimeOffset start, DateTimeOffset end, DateTimeOffset now) =>
        FromAttendee("COUNTER", e, attendee, partStat, start, end, now);

    /// <summary>
    /// The organizer turns down a proposed time: iTIP DECLINECOUNTER (RFC 5546 3.2.8) to the attendee who sent the COUNTER, for the
    /// same UID (and RECURRENCE-ID); the meeting stays as it was. No times or summary: the method carries none.
    /// </summary>
    public static string DeclineCounter(CalendarEvent counter, CalendarPerson proposer, DateTimeOffset now, string? comment = null)
    {
        var sb = new StringBuilder();
        void Add(string line) => Fold(sb, line);
        Add("BEGIN:VCALENDAR");
        Add("PRODID:-//BlueMail//BlueMail//EN");
        Add("VERSION:2.0");
        Add("METHOD:DECLINECOUNTER");
        Add("BEGIN:VEVENT");
        Add("UID:" + EscapeText(counter.Uid));
        Add("DTSTAMP:" + Utc(now));
        Add("SEQUENCE:" + counter.Sequence.ToString(CultureInfo.InvariantCulture));
        if (counter.RecurrenceAt is { } at)
        {
            Add(counter.AllDay ? "RECURRENCE-ID;VALUE=DATE:" + at.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "RECURRENCE-ID:" + Utc(at));
        }
        else if (counter.RecurrenceId is { } rid)
        {
            Add("RECURRENCE-ID:" + rid);
        }

        if (counter.Organizer is { } o)
        {
            Add("ORGANIZER" + Cn(o.Name) + ":mailto:" + o.Address);
        }

        Add("ATTENDEE" + Cn(proposer.Name) + ":mailto:" + proposer.Address);
        if (!string.IsNullOrWhiteSpace(comment))
        {
            Add("COMMENT:" + EscapeText(comment.Trim()));
        }

        Add("END:VEVENT");
        Add("END:VCALENDAR");
        return sb.ToString();
    }

    private static string FromAttendee(string method, CalendarEvent e, CalendarPerson attendee, string partStat, DateTimeOffset? start, DateTimeOffset? end,
        DateTimeOffset now, string? comment = null)
    {
        var sb = new StringBuilder();
        void Add(string line) => Fold(sb, line);
        Add("BEGIN:VCALENDAR");
        Add("PRODID:-//BlueMail//BlueMail//EN");
        Add("VERSION:2.0");
        Add("METHOD:" + method);
        Add("BEGIN:VEVENT");
        Add("UID:" + EscapeText(e.Uid));
        Add("DTSTAMP:" + Utc(now));
        Add("SEQUENCE:" + e.Sequence.ToString(CultureInfo.InvariantCulture));
        if (e.RecurrenceAt is { } at)
        {
            Add(e.AllDay ? "RECURRENCE-ID;VALUE=DATE:" + at.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "RECURRENCE-ID:" + Utc(at));
        }
        else if (e.RecurrenceId is { } rid)
        {
            Add("RECURRENCE-ID:" + rid);
        }

        if (e.Organizer is { } o)
        {
            Add("ORGANIZER" + Cn(o.Name) + ":mailto:" + o.Address);
        }

        Add("ATTENDEE;PARTSTAT=" + partStat + Cn(attendee.Name) + ":mailto:" + attendee.Address);
        if (start is { } s)
        {
            Add(e.AllDay ? "DTSTART;VALUE=DATE:" + s.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "DTSTART:" + Utc(s));
        }

        if (end is { } en)
        {
            Add(e.AllDay ? "DTEND;VALUE=DATE:" + en.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "DTEND:" + Utc(en));
        }

        if (e.Summary is { } sum)
        {
            Add("SUMMARY:" + EscapeText(sum));
        }

        if (!string.IsNullOrWhiteSpace(comment))
        {
            // The attendee's note with the answer (RFC 5545 3.8.1.4), as Outlook's "Edit the response before sending".
            Add("COMMENT:" + EscapeText(comment.Trim()));
        }

        Add("END:VEVENT");
        Add("END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>The rule of an all-day series: UNTIL is a date like its DTSTART (RFC 5545 3.3.10, BUG-607).</summary>
    private static string UntilDate(string rule) => string.Join(';', rule.Split(';').Select(p =>
        p.StartsWith("UNTIL=", StringComparison.OrdinalIgnoreCase) && p.IndexOf('T', 6) is var t and > 0 ? p[..t] : p));

    /// <summary>
    /// An organizer's iTIP REQUEST or CANCEL (RFC 5546 3.2.2 / 3.2.5). A recurring event is written in its own zone
    /// (TZID + VTIMEZONE from the system rules) so every occurrence keeps its wall time; others in UTC.
    /// </summary>
    public static string Organizer(string method, CalendarEvent e, TimeZoneInfo zone, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        void Add(string line) => Fold(sb, line);
        Add("BEGIN:VCALENDAR");
        Add("PRODID:-//BlueMail//BlueMail//EN");
        Add("VERSION:2.0");
        Add("METHOD:" + method);
        var zoned = e.RecurrenceRule is not null && !e.AllDay && zone != TimeZoneInfo.Utc;
        if (zoned && e.Start is { } first)
        {
            foreach (var line in VTimeZone(zone, first))
            {
                Add(line);
            }
        }

        WriteEvent(sb, method, e, zone, zoned, now);
        foreach (var one in e.Overrides)
        {
            WriteEvent(sb, method, one, zone, zoned, now); // the meetings of the series changed on their own (RFC 5546 3.2.2)
        }

        Add("END:VCALENDAR");
        return sb.ToString();
    }

    private static void WriteEvent(StringBuilder sb, string method, CalendarEvent e, TimeZoneInfo zone, bool zoned, DateTimeOffset now)
    {
        void Add(string line) => Fold(sb, line);
        Add("BEGIN:VEVENT");
        Add("UID:" + EscapeText(e.Uid));
        Add("DTSTAMP:" + Utc(now));
        Add("SEQUENCE:" + e.Sequence.ToString(CultureInfo.InvariantCulture));
        if (e.RecurrenceAt is { } at)
        {
            Add(e.RecurrenceIsDate ? "RECURRENCE-ID;VALUE=DATE:" + at.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : zoned ? "RECURRENCE-ID;TZID=" + zone.Id + ":" + TimeZoneInfo.ConvertTime(at, zone).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)
                : "RECURRENCE-ID:" + Utc(at));
        }

        if (e.Organizer is { } o)
        {
            Add("ORGANIZER" + Cn(o.Name) + ":mailto:" + o.Address);
        }

        foreach (var a in e.Attendees)
        {
            Add("ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=" + (a.PartStat ?? "NEEDS-ACTION") + ";RSVP=TRUE" + Cn(a.Name) + ":mailto:" + a.Address);
        }

        string Time(string name, DateTimeOffset t) => e.AllDay
            ? name + ";VALUE=DATE:" + t.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
            : zoned
                ? name + ";TZID=" + zone.Id + ":" + TimeZoneInfo.ConvertTime(t, zone).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)
                : name + ":" + Utc(t);
        if (e.Start is { } s)
        {
            Add(Time("DTSTART", s));
        }

        if (e.End is { } en)
        {
            Add(Time("DTEND", en));
        }

        if (e.RecurrenceRule is { } rr)
        {
            Add("RRULE:" + (e.AllDay ? UntilDate(rr) : rr));
        }

        foreach (var x in e.ExceptionDates)
        {
            Add(Time("EXDATE", x));
        }

        if (e.Summary is { } sum)
        {
            Add("SUMMARY:" + EscapeText(sum));
        }

        if (e.Location is { } loc)
        {
            Add("LOCATION:" + EscapeText(loc));
        }

        if (e.Description is { } desc)
        {
            Add("DESCRIPTION:" + EscapeText(desc));
        }

        Add("STATUS:" + (method == "CANCEL" || e.Status == "CANCELLED" ? "CANCELLED" : "CONFIRMED"));
        // Outlook "Show as" and "Private": the standard TRANSP / CLASS, and Outlook's own busy status.
        var showAs = e.ShowAs ?? ShowAs.Busy;
        Add("TRANSP:" + (ShowAs.Available.Contains(showAs) ? "TRANSPARENT" : "OPAQUE"));
        Add("X-MICROSOFT-CDO-BUSYSTATUS:" + showAs);
        if (e.Private)
        {
            Add("CLASS:PRIVATE");
        }

        Add("END:VEVENT");
    }

    /// <summary>
    /// A published calendar (METHOD:PUBLISH, RFC 5546 3.2.1) of many events, for subscribing from other calendar apps.
    /// Each zone's VTIMEZONE is written once; events are written as for invitations.
    /// </summary>
    public static string Publish(string name, IEnumerable<(CalendarEvent Event, TimeZoneInfo Zone)> events, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        void Add(string line) => Fold(sb, line);
        Add("BEGIN:VCALENDAR");
        Add("PRODID:-//BlueMail//BlueMail//EN");
        Add("VERSION:2.0");
        Add("METHOD:PUBLISH");
        Add("X-WR-CALNAME:" + EscapeText(name));
        var zones = new HashSet<string>(StringComparer.Ordinal);
        var bodies = new StringBuilder();
        foreach (var (e, zone) in events)
        {
            var one = Organizer("PUBLISH", e, zone, now);
            var tz = one.IndexOf("BEGIN:VTIMEZONE\r\n", StringComparison.Ordinal);
            if (tz >= 0 && zones.Add(zone.Id))
            {
                var tzEnd = one.IndexOf("END:VTIMEZONE\r\n", tz, StringComparison.Ordinal) + "END:VTIMEZONE\r\n".Length;
                sb.Append(one, tz, tzEnd - tz);
            }

            var ev = one.IndexOf("BEGIN:VEVENT\r\n", StringComparison.Ordinal);
            var evEnd = one.IndexOf("END:VEVENT\r\n", ev, StringComparison.Ordinal) + "END:VEVENT\r\n".Length;
            bodies.Append(one, ev, evEnd - ev);
        }

        sb.Append(bodies);
        Add("END:VCALENDAR");
        return sb.ToString();
    }

    /// <summary>As <see cref="Publish"/>, event by event to <paramref name="to"/>: an export may hold a whole calendar of 50 000.</summary>
    public static async Task WriteAsync(TextWriter to, string name, IAsyncEnumerable<(CalendarEvent Event, TimeZoneInfo Zone)> events, DateTimeOffset now, CancellationToken ct)
    {
        const string end = "END:VCALENDAR\r\n";
        var frame = Publish(name, [], now);
        await to.WriteAsync(frame.AsMemory(0, frame.Length - end.Length), ct);
        var zones = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var (e, zone) in events.WithCancellation(ct))
        {
            var one = Organizer("PUBLISH", e, zone, now);
            var from = one.IndexOf("BEGIN:VTIMEZONE\r\n", StringComparison.Ordinal);
            if (from < 0 || !zones.Add(zone.Id))
            {
                from = one.IndexOf("BEGIN:VEVENT\r\n", StringComparison.Ordinal);
            }

            await to.WriteAsync(one.AsMemory(from, one.Length - end.Length - from), ct);
        }

        await to.WriteAsync(end.AsMemory(), ct);
    }

    /// <summary>
    /// VTIMEZONE (RFC 5545 3.6.5) of a zone for events from <paramref name="at"/> on. Written from the changes of the zone's offset, not
    /// from its adjustment rules: on Linux those are one summer time each with fixed dates, so a series got only winter time, or
    /// "every 29 March". Changes on the same weekday of a month each year become a yearly rule, others are written one by one.
    /// </summary>
    public static IEnumerable<string> VTimeZone(TimeZoneInfo zone, DateTimeOffset at)
    {
        static string Off(TimeSpan t) => (t < TimeSpan.Zero ? "-" : "+") + t.Duration().ToString("hhmm", CultureInfo.InvariantCulture);
        static IEnumerable<string> Part(bool daylight, DateTime start, string? rule, TimeSpan before, TimeSpan after)
        {
            var name = daylight ? "DAYLIGHT" : "STANDARD";
            yield return "BEGIN:" + name;
            yield return "DTSTART:" + start.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
            if (rule is not null)
            {
                yield return "RRULE:" + rule;
            }

            yield return "TZOFFSETFROM:" + Off(before);
            yield return "TZOFFSETTO:" + Off(after);
            yield return "END:" + name;
        }

        var parts = new List<string>();
        var beginning = false; // whether a rule reaches back before the first event
        var changes = OffsetChanges(zone, at.UtcDateTime, out var first, out var end);
        foreach (var kind in changes.GroupBy(c => (c.Before, c.After, c.Daylight)))
        {
            var all = kind.ToList();
            var (from, rule, shift) = YearlyRule(all, end);
            foreach (var c in all.Take(from))
            {
                parts.AddRange(Part(c.Daylight, c.Local, null, c.Before, c.After));
            }

            if (rule is not null)
            {
                var start = all[from].Local.AddSeconds(-shift);
                if (from == 0 && all[0].Utc <= at.UtcDateTime)
                {
                    beginning = true;
                    start = FirstIn1970(start, all.Select(c => c.Local.AddSeconds(-shift).Day).Min());
                }

                parts.AddRange(Part(kind.Key.Daylight, start, rule, kind.Key.Before, kind.Key.After));
            }
        }

        return
        [
            "BEGIN:VTIMEZONE", "TZID:" + zone.Id,
            .. beginning ? [] : Part(false, new DateTime(1970, 1, 1), null, first, first),
            .. parts, "END:VTIMEZONE",
        ];
    }

    /// <summary>A change of a zone's offset; Local is the wall clock just before it, which is how RFC 5545 names the moment.</summary>
    private readonly record struct OffsetChange(DateTime Utc, DateTime Local, TimeSpan Before, TimeSpan After, bool Daylight);

    /// <summary>
    /// The changes from a year before <paramref name="at"/> until 2037, twelve years at the least. That is the last year the system's zone
    /// tables spell out; what .NET makes of the rule behind them is off by a day or a week for some (Cairo, Jerusalem, Santiago).
    /// </summary>
    private static List<OffsetChange> OffsetChanges(TimeZoneInfo zone, DateTime at, out TimeSpan first, out DateTime end)
    {
        var from = new DateTime(Math.Clamp(at.Year, 2, 2027) - 1, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        end = new DateTime(2038, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var result = new List<OffsetChange>();
        var before = first = zone.GetUtcOffset(from);
        for (var t = from; t < end; t = t.AddDays(7))
        {
            var (lo, hi) = (t, t.AddDays(7));
            var after = zone.GetUtcOffset(hi);
            if (after == before)
            {
                continue;
            }

            while (hi - lo > TimeSpan.FromSeconds(1))
            {
                var mid = lo.AddSeconds(Math.Floor((hi - lo).TotalSeconds / 2));
                (lo, hi) = zone.GetUtcOffset(mid) == before ? (mid, hi) : (lo, mid);
            }

            result.Add(new OffsetChange(hi, DateTime.SpecifyKind(hi + before, DateTimeKind.Unspecified), before, after, zone.IsDaylightSavingTime(hi)));
            before = after;
        }

        return result;
    }

    /// <summary>
    /// The rule that the changes from index From on follow until the end, and how many seconds before the change it names: midnight at the
    /// end of "the last Thursday" is some Friday, even of the next month, so there the rule says 23:59:59. No rule: From is the count.
    /// </summary>
    private static (int From, string? Rule, int Shift) YearlyRule(List<OffsetChange> changes, DateTime end)
    {
        const int enough = 10; // years after which each weekday has been seen on its first and last possible day
        (int From, string? Rule, int Shift) best = (changes.Count, null, 0);
        if (changes[^1].Utc < end.AddDays(-370))
        {
            return best; // the zone gave it up
        }

        foreach (var shift in changes[^1].Local.TimeOfDay == TimeSpan.Zero ? [0, 1] : new[] { 0 })
        {
            var last = changes[^1].Local.AddSeconds(-shift);
            var (min, max) = (last.Day, last.Day);
            var from = changes.Count - 1;
            for (; from > 0; from--)
            {
                var (d, next) = (changes[from - 1].Local.AddSeconds(-shift), changes[from].Local.AddSeconds(-shift));
                if (d.Year != next.Year - 1 || d.Month != last.Month || d.DayOfWeek != last.DayOfWeek || d.TimeOfDay != last.TimeOfDay
                    || Math.Max(max, d.Day) - Math.Min(min, d.Day) > 6)
                {
                    break;
                }

                (min, max) = (Math.Min(min, d.Day), Math.Max(max, d.Day));
            }

            if (changes.Count - from >= enough && from < best.From)
            {
                var day = last.DayOfWeek.ToString()[..2].ToUpperInvariant();
                best = (from, "FREQ=YEARLY;BYMONTH=" + last.Month.ToString(CultureInfo.InvariantCulture)
                              + (min % 7 == 1 && min < 28 ? $";BYDAY={(min / 7) + 1}{day}"
                                  : max == DateTime.DaysInMonth(2026, last.Month) ? ";BYDAY=-1" + day
                                  : $";BYDAY={day};BYMONTHDAY={string.Join(',', Enumerable.Range(min, max - min + 1))}"), shift);
            }
        }

        return best;
    }

    /// <summary>The same weekday and time in 1970, in the seven days from <paramref name="day"/> on.</summary>
    private static DateTime FirstIn1970(DateTime like, int day)
    {
        var d = new DateTime(1970, like.Month, day) + like.TimeOfDay;
        return d.AddDays(((int)like.DayOfWeek - (int)d.DayOfWeek + 7) % 7);
    }

    private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static string Cn(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "" : ";CN=\"" + name.Replace("\"", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal) + "\"";

    public static string EscapeText(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(";", "\\;", StringComparison.Ordinal)
        .Replace(",", "\\,", StringComparison.Ordinal).Replace("\r\n", "\\n", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal);

    /// <summary>RFC 5545 3.1: lines longer than 75 octets are folded (never inside a UTF-8 sequence).</summary>
    private static void Fold(StringBuilder sb, string line)
    {
        var bytes = 0;
        var first = true;
        foreach (var rune in line.EnumerateRunes())
        {
            var n = rune.Utf8SequenceLength;
            if (bytes + n > (first ? 75 : 74))
            {
                sb.Append("\r\n ");
                bytes = 0;
                first = false;
            }

            sb.Append(rune.ToString());
            bytes += n;
        }

        sb.Append("\r\n");
    }

    private static IEnumerable<string> Unfold(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t'))
            {
                sb.Append(raw, 1, raw.Length - 1);
                continue;
            }

            if (sb.Length > 0)
            {
                yield return sb.ToString();
            }

            sb.Clear().Append(raw.TrimEnd('\r'));
        }

        if (sb.Length > 0)
        {
            yield return sb.ToString();
        }
    }

    /// <summary>name *(";" param) ":" value; parameter values may be quoted and contain ':' ';' ','.</summary>
    private static Line? ParseLine(string line)
    {
        var i = 0;
        while (i < line.Length && line[i] is not (';' or ':'))
        {
            i++;
        }

        if (i == 0 || i >= line.Length)
        {
            return null;
        }

        var name = line[..i].Trim().ToUpperInvariant();
        var ps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (i < line.Length && line[i] == ';')
        {
            i++;
            var eq = line.IndexOf('=', i);
            if (eq < 0)
            {
                return null;
            }

            var pname = line[i..eq].Trim();
            i = eq + 1;
            var value = new StringBuilder();
            while (i < line.Length && line[i] is not (';' or ':'))
            {
                if (line[i] == '"')
                {
                    var close = line.IndexOf('"', i + 1);
                    if (close < 0)
                    {
                        return null;
                    }

                    value.Append(line, i + 1, close - i - 1);
                    i = close + 1;
                }
                else
                {
                    value.Append(line[i++]);
                }
            }

            ps.TryAdd(pname, value.ToString());
        }

        return i < line.Length && line[i] == ':' ? new Line(name, ps, line[(i + 1)..]) : null;
    }

    private static CalendarPerson Person(Line l)
    {
        var v = l.Value.Trim();
        var address = v.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? v[7..] : v.Contains('@', StringComparison.Ordinal) ? v : "";
        address = Uri.UnescapeDataString(address).Trim();
        // Percent-decoded: "%0D%0A" would end the line we write it into (BUG-172).
        // One well-formed address: "a@x>,b@y" became two in a To header (BUG-398).
        if (address.Length > 254 || address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !BlueMail.Mime.MailboxAddress.IsWellFormed(address))
        {
            address = "";
        }

        // Only the values RFC 5545 names: they are written back into what we send, and a quoted one held ";" and line ends (BUG-398).
        return new CalendarPerson(l.Params.GetValueOrDefault("CN") is { Length: > 0 } cn ? Cut(cn, 200) : null, address,
            Known(l.Params.GetValueOrDefault("PARTSTAT"), PartStats), Known(l.Params.GetValueOrDefault("ROLE"), Roles));
    }

    private static readonly HashSet<string> PartStats = ["NEEDS-ACTION", "ACCEPTED", "DECLINED", "TENTATIVE", "DELEGATED", "COMPLETED", "IN-PROCESS"];
    private static readonly HashSet<string> Roles = ["CHAIR", "REQ-PARTICIPANT", "OPT-PARTICIPANT", "NON-PARTICIPANT"];

    private static string? Known(string? value, HashSet<string> known) =>
        value?.Trim().ToUpperInvariant() is { } v && known.Contains(v) ? v : null;

    private static bool IsDate(Line l) => l.Params.GetValueOrDefault("VALUE")?.Equals("DATE", StringComparison.OrdinalIgnoreCase) == true || l.Value.Trim().Length == 8;

    private static DateTimeOffset? ParseTime(Line l, CalendarZones zones)
    {
        var v = l.Value.Trim();
        if (IsDate(l))
        {
            return DateTime.TryParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && Usable(d)
                ? new DateTimeOffset(d, TimeSpan.Zero) : null;
        }

        var utc = v.EndsWith('Z');
        if (!DateTime.TryParseExact(utc ? v[..^1] : v, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) || !Usable(local))
        {
            return null;
        }

        if (utc)
        {
            return new DateTimeOffset(local, TimeSpan.Zero);
        }

        return new DateTimeOffset(local, zones.OffsetAt(l.Params.GetValueOrDefault("TZID"), local));
    }

    /// <summary>
    /// A time in the first or last years there are cannot be moved to another zone or be given a length: it threw, and the message's
    /// invitation could not be opened (BUG-474). 1604 is the year programs give a birthday without one.
    /// </summary>
    private static bool Usable(DateTime t) => t.Year is >= 1600 and < 3000;

    private static bool TryOffset(string v, out TimeSpan offset)
    {
        offset = default;
        v = v.Trim();
        if (v.Length is not (5 or 7) || v[0] is not ('+' or '-')
            || !int.TryParse(v.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(v.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m > 59 || (h * 60) + m > 14 * 60) // DateTimeOffset takes 14 hours at most
        {
            return false;
        }

        offset = new TimeSpan(h, m, 0) * (v[0] == '-' ? -1 : 1);
        return true;
    }

    private static readonly TimeSpan MaxDuration = TimeSpan.FromDays(3660);

    /// <summary>RFC 5545 3.3.6 duration, at most ten years: [+-]P(nW | nD[T nH nM nS] | T nH nM nS).</summary>
    public static bool TryDuration(string v, out TimeSpan span)
    {
        span = TimeSpan.Zero;
        v = v.Trim().ToUpperInvariant();
        var sign = 1;
        if (v.StartsWith('-') || v.StartsWith('+'))
        {
            sign = v[0] == '-' ? -1 : 1;
            v = v[1..];
        }

        if (!v.StartsWith('P') || v.Length < 3)
        {
            return false;
        }

        var inTime = false;
        var number = 0L;
        var digits = 0;
        foreach (var c in v[1..])
        {
            if (char.IsAsciiDigit(c))
            {
                number = number * 10 + (c - '0');
                if (++digits > 6)
                {
                    return false;
                }

                continue;
            }

            if (c == 'T')
            {
                inTime = true;
                continue;
            }

            if (digits == 0)
            {
                return false;
            }

            TimeSpan? part = (c, inTime) switch
            {
                ('W', false) => TimeSpan.FromDays(7 * number),
                ('D', false) => TimeSpan.FromDays(number),
                ('H', true) => TimeSpan.FromHours(number),
                ('M', true) => TimeSpan.FromMinutes(number),
                ('S', true) => TimeSpan.FromSeconds(number),
                _ => null,
            };
            if (part is null)
            {
                return false;
            }

            span += part.Value;
            if (span > MaxDuration)
            {
                return false;
            }

            number = 0;
            digits = 0;
        }

        span *= sign;
        return digits == 0;
    }

    private static string? Text(string? v, int max)
    {
        if (v is null)
        {
            return null;
        }

        var sb = new StringBuilder(v.Length);
        for (var i = 0; i < v.Length; i++)
        {
            if (v[i] == '\\' && i + 1 < v.Length)
            {
                var n = v[++i];
                sb.Append(n is 'n' or 'N' ? '\n' : n);
            }
            else
            {
                sb.Append(v[i]);
            }
        }

        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : Cut(s, max);
    }

    private static string Cut(string s, int max) => TextCut.At(s, max);
}
