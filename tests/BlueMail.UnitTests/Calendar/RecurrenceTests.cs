using BlueMail.Application.Features.Calendar;

namespace BlueMail.UnitTests.Calendar;

/// <summary>RRULE expansion, with examples from RFC 5545 3.8.5.3.</summary>
public sealed class RecurrenceTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Hanoi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");

    private static DateTimeOffset At(TimeZoneInfo z, int y, int m, int d, int h = 9, int min = 0)
    {
        var local = new DateTime(y, m, d, h, min, 0);
        return new DateTimeOffset(local, z.GetUtcOffset(local));
    }

    private static List<DateTime> Local(IEnumerable<DateTimeOffset> xs, TimeZoneInfo z) => xs.Select(x => TimeZoneInfo.ConvertTime(x, z).DateTime).ToList();

    private static IReadOnlyList<DateTimeOffset> Run(string rule, DateTimeOffset start, TimeZoneInfo z, DateTimeOffset from, DateTimeOffset to) =>
        Recurrence.Expand(start, TimeSpan.FromHours(1), RecurrenceRule.Parse(rule), z, from, to);

    [Fact]
    public void Daily_for_10_occurrences()
    {
        var start = At(NewYork, 1997, 9, 2);
        var r = Run("FREQ=DAILY;COUNT=10", start, NewYork, start, start.AddYears(1));
        Local(r, NewYork).Should().Equal(Enumerable.Range(0, 10).Select(i => new DateTime(1997, 9, 2, 9, 0, 0).AddDays(i)));
    }

    [Fact]
    public void Weekly_keeps_the_wall_time_across_daylight_saving()
    {
        // 1997-10-26 is the end of daylight saving in New York: 09:00 local stays 09:00, the UTC offset changes.
        var start = At(NewYork, 1997, 10, 21);
        var r = Run("FREQ=WEEKLY;COUNT=3", start, NewYork, start, start.AddMonths(2));
        Local(r, NewYork).Select(d => d.Hour).Should().AllBeEquivalentTo(9);
        r[0].Offset.Should().Be(TimeSpan.FromHours(-4));
        r[1].Offset.Should().Be(TimeSpan.FromHours(-5));
    }

    [Fact]
    public void Every_other_week_on_monday_wednesday_friday_until_a_date()
    {
        // RFC 5545: "Every other week on Monday, Wednesday, and Friday until December 24, 1997, starting on Monday, September 1, 1997".
        var start = At(NewYork, 1997, 9, 1);
        var r = Run("FREQ=WEEKLY;INTERVAL=2;UNTIL=19971224T000000Z;WKST=SU;BYDAY=MO,WE,FR", start, NewYork, start, start.AddYears(1));
        r.Should().HaveCount(25);
        Local(r, NewYork).Take(6).Select(d => d.Day).Should().Equal(1, 3, 5, 15, 17, 19);
        Local(r, NewYork).Last().Should().Be(new DateTime(1997, 12, 22, 9, 0, 0));
    }

    [Theory] // A day, or a time without "Z", is one of the calendar the series is in, not of UTC.
    [InlineData("America/Los_Angeles", 19, "20261218", 5)] // the 18th at 19:00 is the 19th in UTC
    [InlineData("Asia/Ho_Chi_Minh", 6, "20261218", 5)] // the 19th at 06:00 is the 18th in UTC
    [InlineData("America/Los_Angeles", 19, "20261218T190000", 5)]
    [InlineData("Asia/Ho_Chi_Minh", 6, "20261218T055959", 4)]
    [InlineData("America/Los_Angeles", 19, "20261218T235959Z", 4)] // in UTC as it says
    [InlineData("America/Los_Angeles", 19, "20261219T030000Z", 5)]
    public void The_last_day_of_a_series_is_a_day_where_the_series_is(string zone, int hour, string until, int count)
    {
        var z = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var start = At(z, 2026, 12, 14, hour);
        Run("FREQ=DAILY;UNTIL=" + until, start, z, start, start.AddDays(30)).Should().HaveCount(count);
    }

    [Fact]
    public void Monthly_on_the_first_friday_and_the_last_day()
    {
        var start = At(Hanoi, 2026, 1, 2);
        Local(Run("FREQ=MONTHLY;COUNT=4;BYDAY=1FR", start, Hanoi, start, start.AddYears(1)), Hanoi).Select(d => d.ToString("yyyy-MM-dd"))
            .Should().Equal("2026-01-02", "2026-02-06", "2026-03-06", "2026-04-03");
        var end = At(Hanoi, 2026, 1, 31);
        Local(Run("FREQ=MONTHLY;COUNT=3;BYMONTHDAY=-1", end, Hanoi, end, end.AddYears(1)), Hanoi).Select(d => d.Day).Should().Equal(31, 28, 31);
    }

    [Fact]
    public void Monthly_on_the_31st_skips_short_months()
    {
        var start = At(Hanoi, 2026, 1, 31);
        Local(Run("FREQ=MONTHLY;COUNT=4", start, Hanoi, start, start.AddYears(2)), Hanoi).Select(d => d.Month).Should().Equal(1, 3, 5, 7);
    }

    [Fact]
    public void Yearly_birthday_and_the_window_only_returns_what_overlaps()
    {
        var start = At(Hanoi, 2000, 2, 29);
        var r = Run("FREQ=YEARLY", start, Hanoi, At(Hanoi, 2020, 1, 1), At(Hanoi, 2030, 1, 1));
        Local(r, Hanoi).Select(d => d.Year).Should().Equal(2020, 2024, 2028);
    }

    [Fact]
    public void Excluded_dates_and_events_without_a_rule()
    {
        var start = At(Hanoi, 2026, 11, 2);
        var r = Recurrence.Expand(start, TimeSpan.FromHours(1), RecurrenceRule.Parse("FREQ=DAILY;COUNT=3"), Hanoi, start, start.AddDays(10), [start.AddDays(1)]);
        r.Should().Equal(start, start.AddDays(2));
        Recurrence.Expand(start, TimeSpan.FromHours(1), null, Hanoi, start.AddMinutes(30), start.AddDays(1)).Should().Equal(start);
        Recurrence.Expand(start, TimeSpan.FromHours(1), null, Hanoi, start.AddHours(1), start.AddDays(1)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("FREQ=SECONDLY")]
    [InlineData("FREQ=DAILY;BYSETPOS=1")]
    [InlineData("FREQ=WEEKLY;BYDAY=XX")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=0")]
    [InlineData("COUNT=3")]
    [InlineData("FREQ=DAILY;INTERVAL=0")]
    [InlineData("FREQ=MONTHLY;BYWEEKNO=20")]
    [InlineData("FREQ=WEEKLY;BYYEARDAY=100")]
    [InlineData("FREQ=MONTHLY;BYYEARDAY=100")]
    [InlineData("FREQ=DAILY;BYHOUR=24")]
    [InlineData("FREQ=DAILY;BYSECOND=5")]
    [InlineData("FREQ=WEEKLY;WKST=2MO")]
    public void Rules_we_cannot_expand_parse_to_null(string rule) => RecurrenceRule.Parse(rule).Should().BeNull();

    [Fact]
    public void Huge_intervals_and_endless_rules_stop()
    {
        var start = At(Hanoi, 2026, 1, 1);
        Run("FREQ=DAILY;INTERVAL=1000", start, Hanoi, start, start.AddYears(100)).Should().HaveCount(37);
        Run("FREQ=DAILY", start, Hanoi, start, start.AddYears(10)).Should().HaveCount(Recurrence.MaxOccurrences);
        Run("FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30", start, Hanoi, start, start.AddYears(5)).Should().BeEmpty();
    }

    [Fact]
    public void The_third_tuesday_wednesday_or_thursday_of_the_month_by_setpos()
    {
        // RFC 5545: "The third instance into the month of one of Tuesday, Wednesday, or Thursday, for the next 3 months".
        var start = At(NewYork, 1997, 9, 4);
        var r = Run("FREQ=MONTHLY;COUNT=3;BYDAY=TU,WE,TH;BYSETPOS=3", start, NewYork, start, start.AddYears(1));
        Local(r, NewYork).Should().Equal(new DateTime(1997, 9, 4, 9, 0, 0), new DateTime(1997, 10, 7, 9, 0, 0), new DateTime(1997, 11, 6, 9, 0, 0));
    }

    [Fact]
    public void The_second_to_last_weekday_of_the_month_by_setpos()
    {
        // RFC 5545: "The second-to-last weekday of the month" (Outlook's "last weekday" is the same with BYSETPOS=-1).
        var start = At(NewYork, 1997, 9, 29);
        var r = Run("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-2", start, NewYork, start, At(NewYork, 1998, 4, 1));
        Local(r, NewYork).Select(d => d.Date).Should().Equal(
            new DateTime(1997, 9, 29), new DateTime(1997, 10, 30), new DateTime(1997, 11, 27), new DateTime(1997, 12, 30),
            new DateTime(1998, 1, 29), new DateTime(1998, 2, 26), new DateTime(1998, 3, 30));
        Local(Run("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", At(Hanoi, 2027, 1, 29), Hanoi, At(Hanoi, 2027, 1, 1), At(Hanoi, 2027, 5, 1)), Hanoi)
            .Select(d => d.Date).Should().Equal(new DateTime(2027, 1, 29), new DateTime(2027, 2, 26), new DateTime(2027, 3, 31), new DateTime(2027, 4, 30));
    }

    [Fact]
    public void Every_friday_the_13th_needs_both_the_day_of_month_and_the_weekday()
    {
        // RFC 5545: "Every Friday the 13th" (the start itself is excluded there with EXDATE; here the range starts after it).
        var start = At(NewYork, 1997, 9, 2);
        var r = Run("FREQ=MONTHLY;BYDAY=FR;BYMONTHDAY=13", start, NewYork, start.AddDays(1), At(NewYork, 2000, 12, 31));
        Local(r, NewYork).Select(d => d.Date).Should().Equal(
            new DateTime(1998, 2, 13), new DateTime(1998, 3, 13), new DateTime(1998, 11, 13), new DateTime(1999, 8, 13), new DateTime(2000, 10, 13));
    }

    [Fact]
    public void Bysetpos_alone_or_out_of_range_is_not_expanded()
    {
        RecurrenceRule.Parse("FREQ=MONTHLY;BYSETPOS=1").Should().BeNull();
        RecurrenceRule.Parse("FREQ=MONTHLY;BYDAY=MO;BYSETPOS=0").Should().BeNull();
        RecurrenceRule.Parse("FREQ=MONTHLY;BYDAY=MO;BYSETPOS=400").Should().BeNull();
        RecurrenceRule.Parse("FREQ=YEARLY;BYMONTH=3;BYDAY=SU;BYSETPOS=-1")!.BySetPos.Should().Equal(-1);
    }

    [Fact]
    public void Monday_of_week_number_20_rfc_5545()
    {
        var start = At(NewYork, 1997, 5, 12);
        var r = Run("FREQ=YEARLY;BYWEEKNO=20;BYDAY=MO", start, NewYork, start, At(NewYork, 2000, 1, 1));
        Local(r, NewYork).Should().Equal(new DateTime(1997, 5, 12, 9, 0, 0), new DateTime(1998, 5, 11, 9, 0, 0), new DateTime(1999, 5, 17, 9, 0, 0));
    }

    [Fact]
    public void Every_third_year_on_days_1_100_and_200_rfc_5545()
    {
        var start = At(NewYork, 1997, 1, 1);
        var r = Run("FREQ=YEARLY;INTERVAL=3;COUNT=10;BYYEARDAY=1,100,200", start, NewYork, start, At(NewYork, 2010, 1, 1));
        Local(r, NewYork).Select(d => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).Should().Equal(
            "1997-01-01", "1997-04-10", "1997-07-19", "2000-01-01", "2000-04-09", "2000-07-18", "2003-01-01", "2003-04-10", "2003-07-19", "2006-01-01");
    }

    [Fact]
    public void Every_20_minutes_from_9_to_16_40_rfc_5545()
    {
        var start = At(NewYork, 1997, 9, 2);
        var r = Local(Run("FREQ=DAILY;BYHOUR=9,10,11,12,13,14,15,16;BYMINUTE=0,20,40", start, NewYork, start, At(NewYork, 1997, 9, 4, 0)), NewYork);
        r.Should().HaveCount(48);
        r[0].Should().Be(new DateTime(1997, 9, 2, 9, 0, 0));
        r[1].Should().Be(new DateTime(1997, 9, 2, 9, 20, 0));
        r[23].Should().Be(new DateTime(1997, 9, 2, 16, 40, 0));
        r[24].Should().Be(new DateTime(1997, 9, 3, 9, 0, 0));
    }

    [Fact]
    public void The_week_start_changes_which_days_a_two_weekly_rule_picks_rfc_5545()
    {
        var start = At(NewYork, 1997, 8, 5);
        Local(Run("FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=MO", start, NewYork, start, start.AddYears(1)), NewYork).Select(d => d.Day)
            .Should().Equal(5, 10, 19, 24);
        Local(Run("FREQ=WEEKLY;INTERVAL=2;COUNT=4;BYDAY=TU,SU;WKST=SU", start, NewYork, start, start.AddYears(1)), NewYork).Select(d => d.Day)
            .Should().Equal(5, 17, 19, 31);
    }

    [Fact]
    public void The_last_week_of_the_year_and_the_last_day_of_the_year()
    {
        // Week 1 of 2026 starts Monday 2025-12-29; 2026 has 53 ISO weeks (it starts on a Thursday), the last from 2026-12-28.
        var start = At(Hanoi, 2025, 12, 29);
        Local(Run("FREQ=YEARLY;BYWEEKNO=1,-1;BYDAY=MO", start, Hanoi, start, At(Hanoi, 2027, 1, 1)), Hanoi).Select(d => d.Date)
            .Should().Equal(new DateTime(2025, 12, 29), new DateTime(2026, 12, 28));
        Local(Run("FREQ=YEARLY;BYYEARDAY=-1", At(Hanoi, 2024, 12, 31), Hanoi, At(Hanoi, 2024, 1, 1), At(Hanoi, 2026, 1, 1)), Hanoi).Select(d => d.Date)
            .Should().Equal(new DateTime(2024, 12, 31), new DateTime(2025, 12, 31));
    }

    [Fact]
    public void Monday_of_the_20th_week_counted_in_the_year_rfc_5545()
    {
        var start = At(NewYork, 1997, 5, 19);
        Local(Run("FREQ=YEARLY;BYDAY=20MO", start, NewYork, start, At(NewYork, 2000, 1, 1)), NewYork).Select(d => d.Date)
            .Should().Equal(new DateTime(1997, 5, 19), new DateTime(1998, 5, 18), new DateTime(1999, 5, 17));
    }

    [Theory]
    [InlineData("FREQ=YEARLY;BYWEEKNO=-1,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51,52,53;BYDAY=MO,TU,WE,TH,FR,SA,SU;BYHOUR=0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23;BYMINUTE=0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51,52,53,54,55,56,57,58,59")]
    [InlineData("FREQ=YEARLY;BYYEARDAY=366;BYMONTH=1")]
    [InlineData("FREQ=YEARLY;BYWEEKNO=53;BYDAY=MO;BYMONTH=6")]
    [InlineData("FREQ=YEARLY;BYDAY=53MO;BYHOUR=0,12")]
    [InlineData("FREQ=MINUTELY;BYMONTH=2;BYMONTHDAY=30")]
    [InlineData("FREQ=MINUTELY")]
    [InlineData("FREQ=HOURLY;BYMINUTE=0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51,52,53,54,55,56,57,58,59")]
    public void Rules_from_strangers_that_produce_much_or_nothing_stay_bounded(string rule)
    {
        // An invitation from outside can carry any rule: expanding it over a far window must stay quick and capped.
        var start = At(Hanoi, 2, 1, 1, 0);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = Run(rule, start, Hanoi, At(Hanoi, 9000, 1, 1, 0), At(Hanoi, 9998, 1, 1, 0));
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        r.Count.Should().BeLessThanOrEqualTo(Recurrence.MaxOccurrences);
    }

    [Fact]
    public void Every_15_minutes_and_every_hour_and_a_half_rfc_5545()
    {
        var start = At(NewYork, 1997, 9, 2);
        Local(Run("FREQ=MINUTELY;INTERVAL=15;COUNT=6", start, NewYork, start, start.AddDays(1)), NewYork).Select(d => d.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal("09:00", "09:15", "09:30", "09:45", "10:00", "10:15");
        Local(Run("FREQ=MINUTELY;INTERVAL=90;COUNT=4", start, NewYork, start, start.AddDays(1)), NewYork).Select(d => d.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal("09:00", "10:30", "12:00", "13:30");
    }

    [Fact]
    public void Every_20_minutes_from_9_to_16_40_written_as_minutely_rfc_5545()
    {
        var start = At(NewYork, 1997, 9, 2);
        var byDaily = Run("FREQ=DAILY;BYHOUR=9,10,11,12,13,14,15,16;BYMINUTE=0,20,40", start, NewYork, start, At(NewYork, 1997, 9, 5, 0));
        var byMinutely = Run("FREQ=MINUTELY;INTERVAL=20;BYHOUR=9,10,11,12,13,14,15,16", start, NewYork, start, At(NewYork, 1997, 9, 5, 0));
        byMinutely.Should().HaveCount(72).And.Equal(byDaily);
    }
}

/// <summary>BUG-310: rules that never match cost a bounded amount of work, alone and across one request's events.</summary>
[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)]
public sealed class RecurrenceBudgetTests
{
    private const string Hourly30Feb = "FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30;BYHOUR=0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23;"
        + "BYMINUTE=0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37,38,39,40,41,42,43,44,45,46,47,48,49,50,51,52,53,54,55,56,57,58,59";

    private static readonly DateTimeOffset Start = new(1970, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Events_that_never_match_share_one_request_budget()
    {
        var budget = new ExpansionBudget(ExpansionBudget.PerRequest);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 200; i++)
        {
            foreach (var rule in new[] { Hourly30Feb, "FREQ=DAILY;BYMONTH=2;BYMONTHDAY=30" })
            {
                Recurrence.Expand(Start, TimeSpan.FromHours(1), RecurrenceRule.Parse(rule), TimeZoneInfo.Utc, From, To, null, budget).Should().BeEmpty();
            }
        }

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "400 such events once took minutes");
        budget.Left.Should().BeLessThanOrEqualTo(0);
    }

    [Fact]
    public void A_long_running_daily_series_still_expands_within_the_budget()
    {
        var budget = new ExpansionBudget(ExpansionBudget.PerRequest);
        for (var i = 0; i < 20; i++)
        {
            Recurrence.Expand(new DateTimeOffset(1990, 1, 1, 9, 0, 0, TimeSpan.Zero), TimeSpan.FromHours(1), RecurrenceRule.Parse("FREQ=DAILY"),
                TimeZoneInfo.Utc, From, To, null, budget).Should().HaveCount(31);
        }

        budget.Left.Should().BePositive();
    }
}
