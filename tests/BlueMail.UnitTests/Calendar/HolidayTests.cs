using System.Globalization;
using BlueMail.Application.Features.Calendar;

namespace BlueMail.UnitTests.Calendar;

public class HolidayTests
{
    [Theory]
    [InlineData(2024, "2024-02-10")]
    [InlineData(2025, "2025-01-29")]
    [InlineData(2026, "2026-02-17")]
    [InlineData(2027, "2027-02-06")]
    [InlineData(2007, "2007-02-17")] // Vietnam (UTC+7); the Chinese New Year was on the 18th
    [InlineData(1985, "1985-01-21")] // Vietnam; China a month later
    public void Tet_is_the_first_day_of_the_lunar_year_in_vietnam(int year, string expected) =>
        LunarCalendar.ToSolar(1, 1, year).Should().Be(DateOnly.Parse(expected, CultureInfo.InvariantCulture));

    [Theory]
    [InlineData(2023, "2023-04-29")] // after the leap second month
    [InlineData(2024, "2024-04-18")]
    [InlineData(2025, "2025-04-07")]
    [InlineData(2026, "2026-04-26")]
    public void Hung_kings_day_is_the_tenth_of_the_third_lunar_month(int year, string expected) =>
        LunarCalendar.ToSolar(10, 3, year).Should().Be(DateOnly.Parse(expected, CultureInfo.InvariantCulture));

    [Fact]
    public void A_leap_month_exists_only_where_the_year_has_it()
    {
        LunarCalendar.ToSolar(1, 2, 2023, leap: true).Should().Be(new DateOnly(2023, 3, 22));
        LunarCalendar.ToSolar(1, 2, 2024, leap: true).Should().BeNull();
    }

    [Fact]
    public void Vietnamese_holidays_of_a_year()
    {
        var days = PublicHolidays.In("VN", 2026).ToDictionary(h => h.Code, h => h.Date);
        days["vn.tet_eve"].Should().Be(new DateOnly(2026, 2, 16));
        days["vn.tet3"].Should().Be(new DateOnly(2026, 2, 19));
        days["vn.national_day"].Should().Be(new DateOnly(2026, 9, 2));
        days.Should().HaveCount(9);
    }

    [Fact]
    public void United_states_holidays_follow_their_weekday_rules()
    {
        var days = PublicHolidays.In("US", 2026).ToDictionary(h => h.Code, h => h.Date);
        days["us.mlk"].Should().Be(new DateOnly(2026, 1, 19));
        days["us.memorial"].Should().Be(new DateOnly(2026, 5, 25));
        days["us.labor"].Should().Be(new DateOnly(2026, 9, 7));
        days["us.thanksgiving"].Should().Be(new DateOnly(2026, 11, 26));
        PublicHolidays.In("XX", 2026).Should().BeEmpty();
    }

    [Theory]
    [InlineData("2026-02-17", 1, 1, 2026, false)] // Tết Bính Ngọ
    [InlineData("2026-02-16", 29, 12, 2025, false)] // giao thừa: the last day of the previous lunar year
    [InlineData("2023-03-22", 1, 2, 2023, true)] // tháng 2 nhuận Quý Mão
    [InlineData("2023-02-20", 1, 2, 2023, false)]
    [InlineData("2025-07-25", 1, 6, 2025, true)] // tháng 6 nhuận Ất Tỵ
    [InlineData("2026-11-30", 22, 10, 2026, false)] // new moon of 2026-11-09 starts month 10
    public void Solar_dates_convert_to_vietnamese_lunar_dates(string solar, int day, int month, int year, bool leap) =>
        LunarCalendar.ToLunar(DateOnly.Parse(solar, CultureInfo.InvariantCulture)).Should().Be((day, month, year, leap));

    [Fact]
    public void Every_day_from_2000_to_2040_converts_to_lunar_and_back()
    {
        for (var d = new DateOnly(2000, 1, 1); d <= new DateOnly(2040, 12, 31); d = d.AddDays(1))
        {
            var (day, month, year, leap) = LunarCalendar.ToLunar(d);
            day.Should().BeInRange(1, 30);
            LunarCalendar.ToSolar(day, month, year, leap).Should().Be(d, "{0} is {1}/{2}/{3}{4}", d, day, month, year, leap ? " leap" : "");
        }
    }
}
