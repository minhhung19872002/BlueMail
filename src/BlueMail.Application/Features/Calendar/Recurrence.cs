using System.Globalization;

namespace BlueMail.Application.Features.Calendar;

/// <summary>A parsed RRULE (RFC 5545 3.3.10), the subset calendars send in practice.</summary>
public sealed record RecurrenceRule(
    string Freq,
    int Interval,
    int? Count,
    DateTimeOffset? Until,
    IReadOnlyList<(int Ordinal, DayOfWeek Day)> ByDay,
    IReadOnlyList<int> ByMonthDay,
    IReadOnlyList<int> ByMonth,
    IReadOnlyList<int>? BySetPos = null)
{
    /// <summary>BYYEARDAY (±1..366): days of the year; YEARLY only (N/A for DAILY, WEEKLY, MONTHLY in RFC 5545 3.3.10).</summary>
    public IReadOnlyList<int> ByYearDay { get; init; } = [];

    /// <summary>BYWEEKNO (±1..53, weeks as WKST and the 4-day rule of RFC 5545 define them): YEARLY only.</summary>
    public IReadOnlyList<int> ByWeekNo { get; init; } = [];

    /// <summary>BYHOUR / BYMINUTE: several start times a day (the start's own when absent).</summary>
    public IReadOnlyList<int> ByHour { get; init; } = [];

    public IReadOnlyList<int> ByMinute { get; init; } = [];

    /// <summary>UNTIL was a date, or a time without "Z": it is in the series' own time zone (<see cref="Until"/> holds it as if UTC).</summary>
    public bool UntilLocal { get; init; }

    /// <summary>WKST: the first day of the week (Monday by default).</summary>
    public DayOfWeek WeekStart { get; init; } = DayOfWeek.Monday;

    public static readonly string[] Frequencies = ["MINUTELY", "HOURLY", "DAILY", "WEEKLY", "MONTHLY", "YEARLY"];

    /// <summary>Null for rules we cannot expand (SECONDLY, BYSECOND, BYWEEKNO outside YEARLY…): such events show their first occurrence only.</summary>
    public static RecurrenceRule? Parse(string? rule)
    {
        if (string.IsNullOrWhiteSpace(rule) || rule.Length > 500)
        {
            return null;
        }

        string? freq = null;
        int interval = 1;
        int? count = null;
        DateTimeOffset? until = null;
        var untilLocal = false;
        var byDay = new List<(int, DayOfWeek)>();
        var byMonthDay = new List<int>();
        var byMonth = new List<int>();
        var bySetPos = new List<int>();
        var byYearDay = new List<int>();
        var byWeekNo = new List<int>();
        var byHour = new List<int>();
        var byMinute = new List<int>();
        var weekStart = DayOfWeek.Monday;
        static bool Numbers(string value, int min, int max, bool signed, List<int> into)
        {
            foreach (var d in value.Split(','))
            {
                if (!int.TryParse(d, signed ? NumberStyles.AllowLeadingSign : NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    || (signed && n == 0) || n < (signed ? -max : min) || n > max)
                {
                    return false;
                }

                into.Add(n);
            }

            return true;
        }

        foreach (var part in rule.Trim().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                return null;
            }

            var name = part[..eq].Trim().ToUpperInvariant();
            var value = part[(eq + 1)..].Trim().ToUpperInvariant();
            switch (name)
            {
                case "FREQ":
                    freq = Frequencies.Contains(value) ? value : null;
                    if (freq is null)
                    {
                        return null;
                    }

                    break;
                case "INTERVAL":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out interval) || interval is < 1 or > 1000)
                    {
                        return null;
                    }

                    break;
                case "COUNT":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var c) || c is < 1 or > 10_000)
                    {
                        return null;
                    }

                    count = c;
                    break;
                case "UNTIL":
                    until = ParseUntil(value);
                    untilLocal = !value.EndsWith('Z');
                    if (until is null)
                    {
                        return null;
                    }

                    break;
                case "BYDAY":
                    foreach (var d in value.Split(','))
                    {
                        if (ParseDay(d) is not { } day)
                        {
                            return null;
                        }

                        byDay.Add(day);
                    }

                    break;
                case "BYMONTHDAY":
                    foreach (var d in value.Split(','))
                    {
                        if (!int.TryParse(d, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n == 0 || n is < -31 or > 31)
                        {
                            return null;
                        }

                        byMonthDay.Add(n);
                    }

                    break;
                case "BYMONTH":
                    foreach (var d in value.Split(','))
                    {
                        if (!int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1 or > 12)
                        {
                            return null;
                        }

                        byMonth.Add(n);
                    }

                    break;
                case "BYSETPOS":
                    // Outlook/Google "the last weekday of the month": BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1 (RFC 5545 3.3.10).
                    foreach (var d in value.Split(','))
                    {
                        if (!int.TryParse(d, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n == 0 || n is < -366 or > 366)
                        {
                            return null;
                        }

                        bySetPos.Add(n);
                    }

                    break;
                case "BYYEARDAY":
                    if (!Numbers(value, 1, 366, true, byYearDay))
                    {
                        return null;
                    }

                    break;
                case "BYWEEKNO":
                    if (!Numbers(value, 1, 53, true, byWeekNo))
                    {
                        return null;
                    }

                    break;
                case "BYHOUR":
                    if (!Numbers(value, 0, 23, false, byHour))
                    {
                        return null;
                    }

                    break;
                case "BYMINUTE":
                    if (!Numbers(value, 0, 59, false, byMinute))
                    {
                        return null;
                    }

                    break;
                case "WKST":
                    if (ParseDay(value) is not (0, var wkst))
                    {
                        return null;
                    }

                    weekStart = wkst;
                    break;
                default:
                    return null; // BYSECOND and others: not expanded
            }
        }

        // BYSETPOS only narrows another BYxxx rule's set (RFC 5545 3.3.10); alone it means nothing we can expand.
        if (bySetPos.Count > 0 && byDay.Count == 0 && byMonthDay.Count == 0 && byMonth.Count == 0 && byYearDay.Count == 0 && byWeekNo.Count == 0
            && byHour.Count == 0 && byMinute.Count == 0)
        {
            return null;
        }

        // BYWEEKNO is for YEARLY rules only; BYYEARDAY for YEARLY, HOURLY and MINUTELY (RFC 5545 3.3.10 table).
        if ((byWeekNo.Count > 0 && freq != "YEARLY") || (byYearDay.Count > 0 && freq is "DAILY" or "WEEKLY" or "MONTHLY"))
        {
            return null;
        }

        return freq is null ? null : new RecurrenceRule(freq, interval, count, until, byDay, byMonthDay, byMonth, bySetPos.Count > 0 ? bySetPos : null)
        {
            ByYearDay = byYearDay, ByWeekNo = byWeekNo, ByHour = byHour, ByMinute = byMinute, WeekStart = weekStart, UntilLocal = untilLocal,
        };
    }

    private static DateTimeOffset? ParseUntil(string v)
    {
        if (v.Length == 8 && DateTime.TryParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            // The whole day counts; the last day there is ("for ever" in some programs) has none after it (BUG-474).
            return d.Date == DateTime.MaxValue.Date ? DateTimeOffset.MaxValue : new DateTimeOffset(d.AddDays(1).AddTicks(-1), TimeSpan.Zero);
        }

        var utc = v.EndsWith('Z');
        return DateTime.TryParseExact(utc ? v[..^1] : v, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? new DateTimeOffset(t, TimeSpan.Zero) : null;
    }

    private static (int, DayOfWeek)? ParseDay(string d)
    {
        d = d.Trim();
        if (d.Length < 2)
        {
            return null;
        }

        DayOfWeek? day = d[^2..] switch
        {
            "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday, "TH" => DayOfWeek.Thursday,
            "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday, "SU" => DayOfWeek.Sunday, _ => null,
        };
        if (day is null)
        {
            return null;
        }

        var ord = 0;
        if (d.Length > 2 && (!int.TryParse(d[..^2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ord) || ord == 0 || ord is < -53 or > 53))
        {
            return null;
        }

        return (ord, day.Value);
    }
}

/// <summary>
/// Work an expansion may do: one unit per period stepped, per day looked at and per candidate time built. A rule that never
/// matches (FEBRUARY 30th, with every hour and minute) stepped 100 000 periods of 1440 times for nothing: 1-2 s of CPU per
/// event, and a calendar view or free/busy expands thousands of events (BUG-310). One budget can be shared by every event a
/// request expands; when it is spent the remaining occurrences are left out.
/// </summary>
public sealed class ExpansionBudget(long units)
{
    /// <summary>One request (a calendar view, a free/busy answer).</summary>
    public const long PerRequest = 1_500_000;

    /// <summary>One event.</summary>
    public const long PerEvent = 200_000;

    public long Left { get; private set; } = units;

    public bool Take(long units)
    {
        Left -= units;
        return Left >= 0;
    }
}

/// <summary>
/// Occurrences of a recurring event in a window. Dates are stepped in the event's own wall time (<paramref name="zone"/>),
/// so a 09:00 weekly meeting stays at 09:00 across daylight-saving changes. Expansion is capped (<see cref="MaxOccurrences"/>).
/// </summary>
public static class Recurrence
{
    public const int MaxOccurrences = 1000;

    /// <summary>Start times of the occurrences that overlap [from, to); <paramref name="duration"/> is the event length.</summary>
    public static IReadOnlyList<DateTimeOffset> Expand(DateTimeOffset start, TimeSpan duration, RecurrenceRule? rule, TimeZoneInfo zone,
        DateTimeOffset from, DateTimeOffset to, IReadOnlyCollection<DateTimeOffset>? exceptions = null, ExpansionBudget? shared = null)
    {
        var result = new List<DateTimeOffset>();
        if (rule is null)
        {
            if (start < to && start + duration > from)
            {
                result.Add(start);
            }

            return result;
        }

        var local = TimeZoneInfo.ConvertTime(start, zone).DateTime;
        var produced = 0;
        var steps = 0;
        var budget = new ExpansionBudget(Math.Min(ExpansionBudget.PerEvent, shared?.Left ?? ExpansionBudget.PerEvent));
        var before = budget.Left;
        foreach (var candidate in Candidates(local, rule, budget))
        {
            if (++steps > 200_000)
            {
                break;
            }

            if (candidate < local)
            {
                continue; // RFC 5545: the rule never produces instances before DTSTART
            }

            var at = new DateTimeOffset(candidate, zone.GetUtcOffset(candidate));
            if (rule.Until is { } until && (rule.UntilLocal ? candidate > until.DateTime : at > until))
            {
                break;
            }

            produced++;
            if (rule.Count is { } count && produced > count)
            {
                break;
            }

            if (at >= to)
            {
                break;
            }

            if (at + duration > from && (exceptions is null || !exceptions.Contains(at)))
            {
                result.Add(at);
                if (result.Count >= MaxOccurrences)
                {
                    break;
                }
            }
        }

        shared?.Take(before - Math.Max(0, budget.Left));
        return result;
    }

    /// <summary>
    /// The times taken out of a series, after the series itself moved (BUG-721): what was out on a day is out on that day still, or on the
    /// day it moved to (Mondays became Tuesdays). A time the new series has nothing for stays as it was.
    /// </summary>
    public static List<DateTimeOffset> CarryExceptions(IReadOnlyCollection<DateTimeOffset> exceptions, DateTimeOffset oldStart, TimeZoneInfo oldZone,
        DateTimeOffset start, RecurrenceRule rule, TimeZoneInfo zone)
    {
        var shift = TimeZoneInfo.ConvertTime(start, zone).DateTime - TimeZoneInfo.ConvertTime(oldStart, oldZone).DateTime;
        var days = (TimeZoneInfo.ConvertTime(start, zone).Date - TimeZoneInfo.ConvertTime(oldStart, oldZone).Date).Days;
        var budget = new ExpansionBudget(ExpansionBudget.PerRequest);
        var carried = new List<DateTimeOffset>();
        foreach (var was in exceptions.OrderDescending()) // the coming ones first, should the budget end
        {
            var local = TimeZoneInfo.ConvertTime(was, oldZone).DateTime;
            var wanted = local.Date + (local.TimeOfDay + (shift - TimeSpan.FromDays(days)));
            DateTimeOffset? now = null;
            foreach (var day in days is 0 or < -6 or > 6 ? new[] { 0 } : [0, days])
            {
                var from = local.Date.AddDays(day);
                now = Expand(start, TimeSpan.FromTicks(1), rule, zone, new DateTimeOffset(from, zone.GetUtcOffset(from)),
                        new DateTimeOffset(from.AddDays(1), zone.GetUtcOffset(from.AddDays(1))), null, budget)
                    .OrderBy(x => (TimeZoneInfo.ConvertTime(x, zone).DateTime - wanted.AddDays(day)).Duration()).Select(x => (DateTimeOffset?)x).FirstOrDefault();
                if (now is not null)
                {
                    break;
                }
            }

            carried.Add((now ?? was).ToUniversalTime());
        }

        return [.. carried.Distinct().Order()];
    }

    /// <summary>Candidate local start times in order, period by period.</summary>
    private static IEnumerable<DateTime> Candidates(DateTime start, RecurrenceRule r, ExpansionBudget budget)
    {
        // Several times a day (BYHOUR × BYMINUTE, the start's hour/minute standing in for a missing one): the same every period.
        var hours = r.ByHour.Count > 0 ? r.ByHour : [start.Hour];
        var minutes = r.ByMinute.Count > 0 ? r.ByMinute : [start.Minute];
        var times = hours.SelectMany(h => minutes.Select(m => new TimeSpan(h, m, start.Second))).Distinct().Order().ToList();
        var time = start.TimeOfDay;
        // Periods that stay before year 9999 (DateTime's range).
        var span = (long)r.Interval;
        var maxPeriods = r.Freq switch
        {
            "MINUTELY" => (9998L - start.Year) * 525_600 / span,
            "HOURLY" => (9998L - start.Year) * 8760 / span,
            "DAILY" => (9998L - start.Year) * 365 / span,
            "WEEKLY" => (9998L - start.Year) * 52 / span,
            "MONTHLY" => (9998L - start.Year) * 12 / span,
            _ => (9998L - start.Year) / span,
        };
        for (var period = 0; period < Math.Min(100_000, maxPeriods); period++)
        {
            if (!budget.Take(1))
            {
                yield break;
            }

            if (r.Freq is "HOURLY" or "MINUTELY")
            {
                // Every n hours/minutes of wall time; the BYxxx parts above the frequency limit, BYMINUTE expands HOURLY.
                var at = r.Freq == "HOURLY" ? start.AddHours((double)period * r.Interval) : start.AddMinutes((double)period * r.Interval);
                if (!Filter([at.Date], r with { ByDay = r.ByDay.Where(b => b.Ordinal == 0).ToList() }).Any()
                    || (r.ByYearDay.Count > 0 && !r.ByYearDay.Any(n => at.DayOfYear == (n > 0 ? n : (DateTime.IsLeapYear(at.Year) ? 366 : 365) + n + 1)))
                    || (r.ByHour.Count > 0 && !r.ByHour.Contains(at.Hour))
                    || (r.Freq == "MINUTELY" && r.ByMinute.Count > 0 && !r.ByMinute.Contains(at.Minute)))
                {
                    continue;
                }

                var instants = r.Freq == "HOURLY" && r.ByMinute.Count > 0
                    ? r.ByMinute.Distinct().Order().Select(m => at.Date.AddHours(at.Hour).AddMinutes(m).AddSeconds(at.Second)).ToList()
                    : [at];
                if (r.BySetPos is { Count: > 0 } pos)
                {
                    instants = pos.Select(p => p > 0 ? p - 1 : instants.Count + p).Where(i => i >= 0 && i < instants.Count).Distinct().Order().Select(i => instants[i]).ToList();
                }

                foreach (var x in instants)
                {
                    yield return x;
                }

                continue;
            }

            IEnumerable<DateTime> days;
            switch (r.Freq)
            {
                case "DAILY":
                {
                    var day = start.Date.AddDays((double)period * r.Interval);
                    days = Filter([day], r);
                    break;
                }

                case "WEEKLY":
                {
                    // Weeks start on WKST (Monday by default); BYDAY picks days in the week, else the start's weekday.
                    var weekStart = start.Date.AddDays(-(((int)start.DayOfWeek - (int)r.WeekStart + 7) % 7)).AddDays(7.0 * period * r.Interval);
                    var wanted = r.ByDay.Count > 0 ? r.ByDay.Select(b => b.Day).ToHashSet() : [start.DayOfWeek];
                    days = Enumerable.Range(0, 7).Select(i => weekStart.AddDays(i)).Where(d => wanted.Contains(d.DayOfWeek));
                    days = Filter(days, r with { ByDay = [] });
                    break;
                }

                case "MONTHLY":
                {
                    var month = new DateTime(start.Year, start.Month, 1).AddMonths(period * r.Interval);
                    days = MonthDays(month, r, start);
                    break;
                }

                default: // YEARLY
                {
                    var year = start.Year + period * r.Interval;
                    if (year > 9998)
                    {
                        yield break;
                    }

                    if (r.ByYearDay.Count > 0 || r.ByWeekNo.Count > 0)
                    {
                        days = YearDays(year, r, start);
                        break;
                    }

                    if (r.ByDay.Count > 0 && r.ByMonth.Count == 0 && r.ByMonthDay.Count == 0)
                    {
                        // BYDAY within the year (RFC 5545 3.3.10): "20MO" is the 20th Monday of the year, "MO" every Monday.
                        days = YearWeekdays(year, r.ByDay);
                        break;
                    }

                    var months = r.ByMonth.Count > 0 ? r.ByMonth : [start.Month];
                    days = months.Order().SelectMany(m => MonthDays(new DateTime(year, m, 1), r with { ByMonth = [] }, start));
                    break;
                }
            }

            var dayList = days.Distinct().Order().ToList();
            var perDay = r.ByHour.Count == 0 && r.ByMinute.Count == 0 ? 1 : times.Count;
            if (!budget.Take(dayList.Count * (1L + perDay)))
            {
                yield break;
            }

            var set = dayList.SelectMany(d => r.ByHour.Count == 0 && r.ByMinute.Count == 0 ? [d + time] : times.Select(t => d + t)).ToList();
            if (r.BySetPos is { Count: > 0 } positions)
            {
                // The n-th (or n-th from last) of the period's set.
                set = positions.Select(p => p > 0 ? p - 1 : set.Count + p).Where(i => i >= 0 && i < set.Count).Distinct().Order().Select(i => set[i]).ToList();
            }

            foreach (var d in set)
            {
                yield return d;
            }
        }
    }

    private static IEnumerable<DateTime> MonthDays(DateTime month, RecurrenceRule r, DateTime start)
    {
        var length = DateTime.DaysInMonth(month.Year, month.Month);
        var all = Enumerable.Range(0, length).Select(i => month.AddDays(i)).ToList();
        IEnumerable<DateTime> days;
        if (r.ByMonthDay.Count > 0)
        {
            days = r.ByMonthDay.Select(n => n > 0 ? n : length + n + 1).Where(n => n >= 1 && n <= length).Select(n => month.AddDays(n - 1));
        }
        else if (r.ByDay.Count > 0)
        {
            days = r.ByDay.SelectMany(b =>
            {
                var matching = all.Where(d => d.DayOfWeek == b.Day).ToList();
                if (b.Ordinal == 0)
                {
                    return matching;
                }

                var i = b.Ordinal > 0 ? b.Ordinal - 1 : matching.Count + b.Ordinal;
                return i >= 0 && i < matching.Count ? [matching[i]] : Enumerable.Empty<DateTime>();
            });
        }
        else
        {
            // Same day of month as the start; months without it are skipped (RFC 5545: invalid dates are ignored).
            days = start.Day <= length ? [month.AddDays(start.Day - 1)] : [];
        }

        // BYMONTHDAY with BYDAY ("Friday the 13th"): the listed days that are also those weekdays.
        return Filter(days, r with { ByDay = r.ByMonthDay.Count > 0 ? r.ByDay : [], ByMonthDay = [] });
    }

    /// <summary>
    /// YEARLY with BYYEARDAY or BYWEEKNO: the listed days of the year, or the days of the listed weeks (week 1 holds at least four
    /// days of the year, weeks starting on WKST), narrowed by BYMONTH, BYMONTHDAY and BYDAY (a week without BYDAY: the start's weekday).
    /// </summary>
    private static IEnumerable<DateTime> YearDays(int year, RecurrenceRule r, DateTime start)
    {
        IEnumerable<DateTime> days;
        if (r.ByYearDay.Count > 0)
        {
            var length = DateTime.IsLeapYear(year) ? 366 : 365;
            days = r.ByYearDay.Select(n => n > 0 ? n : length + n + 1).Where(n => n >= 1 && n <= length).Select(n => new DateTime(year, 1, 1).AddDays(n - 1));
            if (r.ByWeekNo.Count > 0)
            {
                var weeks = WeekDays(year, r).ToHashSet();
                days = days.Where(weeks.Contains);
            }
        }
        else
        {
            days = WeekDays(year, r);
            if (r.ByDay.Count == 0 && r.ByMonthDay.Count == 0)
            {
                days = days.Where(d => d.DayOfWeek == start.DayOfWeek);
            }
        }

        return Filter(days, r with { ByDay = r.ByDay.Where(b => b.Ordinal == 0).ToList() });
    }

    private static IEnumerable<DateTime> YearWeekdays(int year, IReadOnlyList<(int Ordinal, DayOfWeek Day)> byDay)
    {
        var first = new DateTime(year, 1, 1);
        var all = Enumerable.Range(0, DateTime.IsLeapYear(year) ? 366 : 365).Select(i => first.AddDays(i)).ToList();
        return byDay.SelectMany(b =>
        {
            var matching = all.Where(d => d.DayOfWeek == b.Day).ToList();
            if (b.Ordinal == 0)
            {
                return matching;
            }

            var i = b.Ordinal > 0 ? b.Ordinal - 1 : matching.Count + b.Ordinal;
            return i >= 0 && i < matching.Count ? [matching[i]] : Enumerable.Empty<DateTime>();
        });
    }

    private static IEnumerable<DateTime> WeekDays(int year, RecurrenceRule r)
    {
        DateTime Week1(int y)
        {
            var jan4 = new DateTime(y, 1, 4); // the week holding 4 January has at least four days of the year
            return jan4.AddDays(-(((int)jan4.DayOfWeek - (int)r.WeekStart + 7) % 7));
        }

        var first = Week1(year);
        var count = year < 9998 ? (int)((Week1(year + 1) - first).TotalDays / 7) : 52;
        return r.ByWeekNo.Select(n => n > 0 ? n : count + n + 1).Where(n => n >= 1 && n <= count)
            .SelectMany(n => Enumerable.Range(0, 7).Select(i => first.AddDays(7 * (n - 1) + i)));
    }

    private static IEnumerable<DateTime> Filter(IEnumerable<DateTime> days, RecurrenceRule r) =>
        days.Where(d => (r.ByMonth.Count == 0 || r.ByMonth.Contains(d.Month))
                        && (r.ByMonthDay.Count == 0 || r.ByMonthDay.Any(n => n > 0 ? d.Day == n : d.Day == DateTime.DaysInMonth(d.Year, d.Month) + n + 1))
                        && (r.ByDay.Count == 0 || r.ByDay.Any(b => b.Day == d.DayOfWeek)));
}
