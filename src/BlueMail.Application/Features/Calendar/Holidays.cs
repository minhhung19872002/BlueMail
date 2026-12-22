using FluentValidation;
namespace BlueMail.Application.Features.Calendar;

/// <summary>
/// The Vietnamese lunisolar calendar (âm lịch), computed for UTC+7 with the astronomical new-moon and solar-longitude
/// approximations published by Hồ Ngọc Đức (after Jean Meeus, "Astronomical Algorithms"). The time zone matters: in some years
/// (2007, 1985) Tết in Vietnam falls on a different day than the Chinese New Year.
/// </summary>
public static class LunarCalendar
{
    private const double TimeZone = 7.0;
    private const int JulianDayOfDayNumberZero = 1721426; // JDN of 0001-01-01 (proleptic Gregorian) = DateOnly.DayNumber 0

    private static int Jdn(DateOnly d) => d.DayNumber + JulianDayOfDayNumberZero;

    private static DateOnly FromJdn(int jdn) => DateOnly.FromDayNumber(jdn - JulianDayOfDayNumberZero);

    /// <summary>The solar date of lunar day/month in lunar year <paramref name="year"/> (non-leap month), or null if it does not exist.</summary>
    public static DateOnly? ToSolar(int day, int month, int year, bool leap = false)
    {
        int a11, b11;
        if (month < 11)
        {
            a11 = LunarMonth11(year - 1);
            b11 = LunarMonth11(year);
        }
        else
        {
            a11 = LunarMonth11(year);
            b11 = LunarMonth11(year + 1);
        }

        var k = (int)Math.Floor(0.5 + ((a11 - 2415021.076998695) / 29.530588853));
        var off = month - 11;
        if (off < 0)
        {
            off += 12;
        }

        if (b11 - a11 > 365)
        {
            var leapOff = LeapMonthOffset(a11);
            var leapMonth = leapOff - 2;
            if (leapMonth < 0)
            {
                leapMonth += 12;
            }

            if (leap && month != leapMonth)
            {
                return null;
            }

            if (leap || off >= leapOff)
            {
                off += 1;
            }
        }
        else if (leap)
        {
            return null;
        }

        return FromJdn(NewMoonDay(k + off) + day - 1);
    }

    /// <summary>
    /// The lunar date of a solar date (Hồ Ngọc Đức, convertSolar2Lunar): day, month (1-12), lunar year and whether the
    /// month is the leap month (tháng nhuận) of that year.
    /// </summary>
    public static (int Day, int Month, int Year, bool Leap) ToLunar(DateOnly date)
    {
        var dayNumber = Jdn(date);
        var k = (int)Math.Floor((dayNumber - 2415021.076998695) / 29.530588853);
        var monthStart = NewMoonDay(k + 1);
        if (monthStart > dayNumber)
        {
            monthStart = NewMoonDay(k);
        }

        var a11 = LunarMonth11(date.Year);
        var b11 = a11;
        int lunarYear;
        if (a11 >= monthStart)
        {
            lunarYear = date.Year;
            a11 = LunarMonth11(date.Year - 1);
        }
        else
        {
            lunarYear = date.Year + 1;
            b11 = LunarMonth11(date.Year + 1);
        }

        var lunarDay = dayNumber - monthStart + 1;
        var diff = (int)Math.Floor((monthStart - a11) / 29.0);
        var leap = false;
        var lunarMonth = diff + 11;
        if (b11 - a11 > 365)
        {
            var leapMonthDiff = LeapMonthOffset(a11);
            if (diff >= leapMonthDiff)
            {
                lunarMonth = diff + 10;
                leap = diff == leapMonthDiff;
            }
        }

        if (lunarMonth > 12)
        {
            lunarMonth -= 12;
        }

        if (lunarMonth >= 11 && diff < 4)
        {
            lunarYear -= 1;
        }

        return (lunarDay, lunarMonth, lunarYear, leap);
    }

    // Day number of the k-th new moon after 1900-01-01, in local time.
    private static int NewMoonDay(int k) => (int)Math.Floor(NewMoon(k) + 0.5 + (TimeZone / 24));

    private static double NewMoon(int k)
    {
        var t = k / 1236.85;
        var t2 = t * t;
        var t3 = t2 * t;
        const double dr = Math.PI / 180;
        var jd1 = 2415020.75933 + (29.53058868 * k) + (0.0001178 * t2) - (0.000000155 * t3);
        jd1 += 0.00033 * Math.Sin((166.56 + (132.87 * t) - (0.009173 * t2)) * dr);
        var m = 359.2242 + (29.10535608 * k) - (0.0000333 * t2) - (0.00000347 * t3);
        var mpr = 306.0253 + (385.81691806 * k) + (0.0107306 * t2) + (0.00001236 * t3);
        var f = 21.2964 + (390.67050646 * k) - (0.0016528 * t2) - (0.00000239 * t3);
        var c1 = ((0.1734 - (0.000393 * t)) * Math.Sin(m * dr)) + (0.0021 * Math.Sin(2 * dr * m));
        c1 = c1 - (0.4068 * Math.Sin(mpr * dr)) + (0.0161 * Math.Sin(dr * 2 * mpr));
        c1 -= 0.0004 * Math.Sin(dr * 3 * mpr);
        c1 = c1 + (0.0104 * Math.Sin(dr * 2 * f)) - (0.0051 * Math.Sin(dr * (m + mpr)));
        c1 = c1 - (0.0074 * Math.Sin(dr * (m - mpr))) + (0.0004 * Math.Sin(dr * ((2 * f) + m)));
        c1 = c1 - (0.0004 * Math.Sin(dr * ((2 * f) - m))) - (0.0006 * Math.Sin(dr * ((2 * f) + mpr)));
        c1 = c1 + (0.0010 * Math.Sin(dr * ((2 * f) - mpr))) + (0.0005 * Math.Sin(dr * ((2 * mpr) + m)));
        var deltaT = t < -11
            ? 0.001 + (0.000839 * t) + (0.0002261 * t2) - (0.00000845 * t3) - (0.000000081 * t * t3)
            : -0.000278 + (0.000265 * t) + (0.000262 * t2);
        return jd1 + c1 - deltaT;
    }

    // Which of the 12 solar-longitude sectors (0..11) the sun is in at the start of that local day.
    private static int SunLongitudeSector(int dayNumber)
    {
        var t = (dayNumber - 0.5 - (TimeZone / 24) - 2451545.0) / 36525;
        var t2 = t * t;
        const double dr = Math.PI / 180;
        var m = 357.52910 + (35999.05030 * t) - (0.0001559 * t2) - (0.00000048 * t * t2);
        var l0 = 280.46645 + (36000.76983 * t) + (0.0003032 * t2);
        var dl = (1.914600 - (0.004817 * t) - (0.000014 * t2)) * Math.Sin(dr * m);
        dl += ((0.019993 - (0.000101 * t)) * Math.Sin(dr * 2 * m)) + (0.000290 * Math.Sin(dr * 3 * m));
        var l = (l0 + dl) * dr;
        l -= Math.PI * 2 * Math.Floor(l / (Math.PI * 2));
        return (int)Math.Floor(l / Math.PI * 6);
    }

    // The day the 11th lunar month (the one with the winter solstice) of that year starts.
    private static int LunarMonth11(int year)
    {
        var off = Jdn(new DateOnly(year, 12, 31)) - 2415021;
        var k = (int)Math.Floor(off / 29.530588853);
        var nm = NewMoonDay(k);
        return SunLongitudeSector(nm) >= 9 ? NewMoonDay(k - 1) : nm;
    }

    private static int LeapMonthOffset(int a11)
    {
        var k = (int)Math.Floor(((a11 - 2415021.076998695) / 29.530588853) + 0.5);
        var i = 1;
        var arc = SunLongitudeSector(NewMoonDay(k + i));
        int last;
        do
        {
            last = arc;
            i++;
            arc = SunLongitudeSector(NewMoonDay(k + i));
        }
        while (arc != last && i < 14);

        return i - 1;
    }
}

/// <summary>Outlook "Add Holidays": public holidays of a country, shown read-only on the user's own calendar.</summary>
public static class PublicHolidays
{
    public static readonly string[] Countries = ["VN", "US"];

    /// <summary>Years the lunar calendar is computed for; at the ends of .NET's calendar the arithmetic threw (BUG-465).</summary>
    public const int FirstYear = 1900;
    public const int LastYear = 2199;

    /// <summary>The holidays of <paramref name="country"/> in a Gregorian year: (date, code) where the code names a translation.</summary>
    public static IReadOnlyList<(DateOnly Date, string Code)> In(string country, int year) => country switch
    {
        _ when year is < FirstYear or > LastYear => [],
        "VN" => Vietnam(year),
        "US" => UnitedStates(year),
        _ => [],
    };

    private static List<(DateOnly, string)> Vietnam(int year)
    {
        var list = new List<(DateOnly, string)> { (new DateOnly(year, 1, 1), "vn.new_year") };
        if (LunarCalendar.ToSolar(1, 1, year) is { } tet)
        {
            list.Add((tet.AddDays(-1), "vn.tet_eve"));
            list.Add((tet, "vn.tet1"));
            list.Add((tet.AddDays(1), "vn.tet2"));
            list.Add((tet.AddDays(2), "vn.tet3"));
        }

        if (LunarCalendar.ToSolar(10, 3, year) is { } hungKings)
        {
            list.Add((hungKings, "vn.hung_kings"));
        }

        list.Add((new DateOnly(year, 4, 30), "vn.reunification"));
        list.Add((new DateOnly(year, 5, 1), "vn.labour"));
        list.Add((new DateOnly(year, 9, 2), "vn.national_day"));
        return list;
    }

    private static List<(DateOnly, string)> UnitedStates(int year)
    {
        DateOnly Nth(int month, DayOfWeek day, int nth) => TaskRecurrence.NthWeekday(new DateOnly(year, month, 1), day, nth);
        return
        [
            (new DateOnly(year, 1, 1), "us.new_year"),
            (Nth(1, DayOfWeek.Monday, 3), "us.mlk"),
            (Nth(2, DayOfWeek.Monday, 3), "us.presidents"),
            (Nth(5, DayOfWeek.Monday, -1), "us.memorial"),
            (new DateOnly(year, 6, 19), "us.juneteenth"),
            (new DateOnly(year, 7, 4), "us.independence"),
            (Nth(9, DayOfWeek.Monday, 1), "us.labor"),
            (Nth(10, DayOfWeek.Monday, 2), "us.columbus"),
            (new DateOnly(year, 11, 11), "us.veterans"),
            (Nth(11, DayOfWeek.Thursday, 4), "us.thanksgiving"),
            (new DateOnly(year, 12, 25), "us.christmas"),
        ];
    }
}

/// <summary>One day of the Vietnamese lunar calendar, shown under the solar date (Outlook "Add a global calendar").</summary>
public sealed record LunarDateDto(DateOnly Date, int Day, int Month, bool Leap);

/// <summary>Lunar dates of the days in [From, To]: pure computation, at most <see cref="LunarDates.MaxDays"/> days.</summary>
public sealed record LunarDatesQuery(DateOnly From, DateOnly To) : MediatR.IRequest<IReadOnlyList<LunarDateDto>>;

public static class LunarDates
{
    public const int MaxDays = 62;
}

public sealed class LunarDatesValidator : FluentValidation.AbstractValidator<LunarDatesQuery>
{
    public LunarDatesValidator()
    {
        RuleFor(x => x).Must(x => x.From.Year >= PublicHolidays.FirstYear && x.To.Year <= PublicHolidays.LastYear && x.To >= x.From && x.To.DayNumber - x.From.DayNumber < LunarDates.MaxDays).WithErrorCode("calendar_window");
    }
}

public sealed class LunarDatesHandler : MediatR.IRequestHandler<LunarDatesQuery, IReadOnlyList<LunarDateDto>>
{
    public Task<IReadOnlyList<LunarDateDto>> Handle(LunarDatesQuery q, CancellationToken ct)
    {
        var list = new List<LunarDateDto>();
        for (var d = q.From; d <= q.To; d = d.AddDays(1))
        {
            var (day, month, _, leap) = LunarCalendar.ToLunar(d);
            list.Add(new LunarDateDto(d, day, month, leap));
        }

        return Task.FromResult<IReadOnlyList<LunarDateDto>>(list);
    }
}
