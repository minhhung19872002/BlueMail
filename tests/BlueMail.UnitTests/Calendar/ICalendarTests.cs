using BlueMail.Application.Features.Calendar;

namespace BlueMail.UnitTests.Calendar;

/// <summary>iCalendar (RFC 5545) as Outlook and Google send invitations, and the iTIP REPLY (RFC 5546) we write.</summary>
public sealed class ICalendarTests
{
    // Outlook style: Windows time zone id with its VTIMEZONE, folded lines, escaped text, CN in quotes.
    internal const string OutlookRequest =
        "BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nPRODID:Microsoft Exchange Server 2010\r\nVERSION:2.0\r\n" +
        "BEGIN:VTIMEZONE\r\nTZID:SE Asia Standard Time\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nTZOFFSETFROM:+0700\r\nTZOFFSETTO:+0700\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n" +
        "BEGIN:VEVENT\r\nORGANIZER;CN=\"Nguyễn Văn An\":mailto:an@doitac.test\r\n" +
        "ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE;CN=minh@bluemail.test:mailto:minh@bluemail.test\r\n" +
        "ATTENDEE;ROLE=OPT-PARTICIPANT;PARTSTAT=ACCEPTED;CN=\"Lan, Trần\":mailto:lan@bluemail.test\r\n" +
        "DESCRIPTION;LANGUAGE=vi-VN:Nội dung: tiến độ\\, rủi ro\\nPhòng họp 3\r\n" +
        "UID:040000008200E00074C5B7101A82E00800000000\r\n SUFFIX\r\n" +
        "SUMMARY;LANGUAGE=vi-VN:Họp tiến độ dự án\r\n" +
        "DTSTART;TZID=SE Asia Standard Time:20261126T090000\r\nDTEND;TZID=SE Asia Standard Time:20261126T100000\r\n" +
        "SEQUENCE:2\r\nLOCATION;LANGUAGE=vi-VN:Phòng 3\\; tầng 5\r\nSTATUS:CONFIRMED\r\n" +
        "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    [Fact]
    public void A_nul_in_an_invitation_is_dropped()
    {
        // PostgreSQL text cannot hold U+0000: answering such an invitation gave a 500 (BUG-486).
        var e = ICalendar.Parse(OutlookRequest.Replace("SUMMARY", "LOCATION:Phòng\u0000 1\r\nSUMMARY", StringComparison.Ordinal))!;
        e.Location.Should().Be("Phòng 1");
    }

    [Fact]
    public void A_strangers_parameters_and_recurrence_id_never_reach_what_we_write()
    {
        // BUG-398: PARTSTAT/ROLE were kept as sent (a quoted value may hold ";" and a bare CR) and written back unescaped into a meeting
        // the user forwards; a RECURRENCE-ID that is not a time was copied raw into our REPLY/COUNTER; an organizer "a@x>,b@y" was
        // kept as one address and became two in a To header.
        var ics = "BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:inj-1\r\nSEQUENCE:0\r\nDTSTART:20270301T090000Z\r\nDTEND:20270301T100000Z\r\n"
            + "RECURRENCE-ID:x\rATTENDEE;PARTSTAT=ACCEPTED:mailto:other@corp.test\r\n"
            + "ORGANIZER:mailto:org@evil.test\r\n"
            + "ATTENDEE;ROLE=\"CHAIR;X-R=1\";PARTSTAT=\"ACCEPTED;SENT-BY=mailto:boss@corp.test;X-A=1\rATTENDEE;CN=CEO:mailto:ceo@corp.test\rX-B=\":mailto:me@bluemail.test\r\n"
            + "ATTENDEE;PARTSTAT=TENTATIVE:mailto:a@x.test>,b@y.test\r\n"
            + "END:VEVENT\r\nEND:VCALENDAR\r\n";
        var e = ICalendar.Parse(ics)!;
        var me = e.Attendees.Single(a => a.Address == "me@bluemail.test");
        (me.PartStat, me.Role).Should().Be(((string?)null, (string?)null), "only the values RFC 5545 names are kept");
        e.Attendees.Should().NotContain(a => a.Address.Contains('>'), "an address that is not one address is dropped");
        e.RecurrenceId.Should().BeNull("a RECURRENCE-ID with a line end in it is not kept");

        var written = ICalendar.Organizer("REQUEST", e, TimeZoneInfo.Utc, DateTimeOffset.UtcNow) + ICalendar.Reply(e, me, "ACCEPTED", DateTimeOffset.UtcNow);
        var lines = written.Split('\r', '\n');
        lines.Should().NotContain(l => l.Contains("SENT-BY", StringComparison.Ordinal) || l.Contains("X-A=", StringComparison.Ordinal) || l.Contains("X-R=", StringComparison.Ordinal));
        lines.Should().NotContain(l => l.Contains("ceo@corp.test", StringComparison.Ordinal) || l.Contains("other@corp.test", StringComparison.Ordinal));
    }

    [Fact]
    public void Outlook_request_reads_people_times_and_text()
    {
        var e = ICalendar.Parse(OutlookRequest)!;
        e.Method.Should().Be("REQUEST");
        e.Uid.Should().Be("040000008200E00074C5B7101A82E00800000000SUFFIX", "folded lines join (RFC 5545 3.1)");
        e.Sequence.Should().Be(2);
        e.Summary.Should().Be("Họp tiến độ dự án");
        e.Location.Should().Be("Phòng 3; tầng 5");
        e.Description.Should().Be("Nội dung: tiến độ, rủi ro\nPhòng họp 3");
        e.Start.Should().Be(new DateTimeOffset(2026, 11, 26, 2, 0, 0, TimeSpan.Zero));
        e.End.Should().Be(new DateTimeOffset(2026, 11, 26, 3, 0, 0, TimeSpan.Zero));
        e.AllDay.Should().BeFalse();
        e.Organizer.Should().Be(new CalendarPerson("Nguyễn Văn An", "an@doitac.test", null, null));
        e.Attendees.Select(a => (a.Address, a.PartStat, a.Name)).Should().Equal(
            ("minh@bluemail.test", "NEEDS-ACTION", "minh@bluemail.test"), ("lan@bluemail.test", "ACCEPTED", "Lan, Trần"));
    }

    [Fact]
    public void Percent_encoded_line_breaks_in_an_address_cannot_add_lines_to_our_answer()
    {
        // BUG-172: the address was percent-decoded and only spaces were refused; it is written back as "mailto:<address>".
        const string text = "BEGIN:VCALENDAR\nMETHOD:REQUEST\nBEGIN:VEVENT\nUID:u1\nDTSTART:20261201T013000Z\nDTEND:20261201T023000Z\n" +
                            "ORGANIZER:mailto:boss@x.test%0D%0AATTENDEE:mailto:evil@x.test\n" +
                            "ATTENDEE;CN=Me:mailto:me@bluemail.test%0AX-EVIL:1\nEND:VEVENT\nEND:VCALENDAR\n";
        var e = ICalendar.Parse(text)!;
        new[] { e.Organizer!.Address }.Concat(e.Attendees.Select(a => a.Address)).Should().OnlyContain(a => !a.Any(char.IsControl));
        var reply = ICalendar.Reply(e, new CalendarPerson("Me", "me@bluemail.test", null, null), "ACCEPTED", DateTimeOffset.UtcNow);
        reply.Should().NotContain("evil@x.test").And.NotContain("X-EVIL");
    }

    [Fact]
    public void An_unknown_zone_falls_back_to_its_vtimezone_offset()
    {
        var text = OutlookRequest.Replace("SE Asia Standard Time", "Custom Zone 42", StringComparison.Ordinal);
        ICalendar.Parse(text)!.Start.Should().Be(new DateTimeOffset(2026, 11, 26, 2, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_zone_named_by_the_sender_keeps_its_summer_time_and_its_days()
    {
        // BUG-716: only the winter offset was read, so a summer meeting stood an hour late, and its series was counted in UTC.
        static string Ics(string observances, string start) => "BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nBEGIN:VTIMEZONE\r\nTZID:Customized Time Zone\r\n" + observances
            + "END:VTIMEZONE\r\nBEGIN:VEVENT\r\nUID:z1\r\nRRULE:FREQ=WEEKLY;BYDAY=MO\r\nDTSTART;TZID=Customized Time Zone:" + start + "\r\nDURATION:PT1H\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        static string Part(string name, string since, string rule, string to) =>
            $"BEGIN:{name}\r\nDTSTART:{since}\r\n{rule}TZOFFSETFROM:+0000\r\nTZOFFSETTO:{to}\r\nEND:{name}\r\n";
        var berlin = Part("STANDARD", "16010101T030000", "RRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=10\r\n", "+0100")
            + Part("DAYLIGHT", "16010101T020000", "RRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=3\r\n", "+0200");
        var e = ICalendar.Parse(Ics(berlin, "20270705T090000"))!;
        (e.Start, e.TimeZone).Should().Be((new DateTimeOffset(2027, 7, 5, 7, 0, 0, TimeSpan.Zero), "Europe/Berlin"));
        ICalendar.Parse(Ics(berlin, "20270104T090000"))!.Start.Should().Be(new DateTimeOffset(2027, 1, 4, 8, 0, 0, TimeSpan.Zero));

        // The southern half of the world, and a zone's history: the latest part counts.
        var sydney = Part("STANDARD", "19700101T030000", "", "+0900") + Part("STANDARD", "20080406T030000", "RRULE:FREQ=YEARLY;BYMONTH=4;BYDAY=1SU\r\n", "+1000")
            + Part("DAYLIGHT", "20081005T020000", "RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=1SU\r\n", "+1100");
        ICalendar.Parse(Ics(sydney, "20270104T090000"))!.TimeZone.Should().Be("Australia/Sydney");

        // Monday at 6 in Hanoi is still Sunday in UTC.
        var hanoi = ICalendar.Parse(Ics(Part("STANDARD", "16010101T000000", "", "+0700"), "20270104T060000"))!;
        var first = new DateTimeOffset(2027, 1, 3, 23, 0, 0, TimeSpan.Zero);
        hanoi.Start.Should().Be(first);
        Recurrence.Expand(first, TimeSpan.FromHours(1), RecurrenceRule.Parse(hanoi.RecurrenceRule!), CalendarLimits.SeriesZone(hanoi.TimeZone, false), first.AddDays(-1), first.AddDays(13))
            .Should().Equal(first, first.AddDays(7));
    }

    [Fact]
    public void A_time_without_a_zone_is_the_readers_own()
    {
        // BUG-717: read as UTC, "9:00" was shown as 16:00 in Vietnam.
        const string text = "BEGIN:VCALENDAR\nMETHOD:REQUEST\nBEGIN:VEVENT\nUID:f1\nDTSTART:20270104T090000\nDTEND:20270104T100000\nEND:VEVENT\nEND:VCALENDAR\n";
        var e = ICalendar.Parse(text, TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"))!;
        (e.Start, e.TimeZone).Should().Be((new DateTimeOffset(2027, 1, 4, 2, 0, 0, TimeSpan.Zero), "Asia/Ho_Chi_Minh"));
        ICalendar.Parse(text)!.Start.Should().Be(new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Google_style_utc_all_day_and_duration()
    {
        const string utc = "BEGIN:VCALENDAR\nMETHOD:REQUEST\nBEGIN:VEVENT\nUID:abc@google.com\nDTSTART:20261201T013000Z\nDURATION:PT1H30M\n" +
                           "ORGANIZER:mailto:x@gmail.com\nEND:VEVENT\nEND:VCALENDAR\n";
        var e = ICalendar.Parse(utc)!;
        e.Start.Should().Be(new DateTimeOffset(2026, 12, 1, 1, 30, 0, TimeSpan.Zero));
        e.End.Should().Be(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));

        const string day = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:d1\r\nDTSTART;VALUE=DATE:20261224\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var d = ICalendar.Parse(day)!;
        d.Method.Should().Be("PUBLISH");
        d.AllDay.Should().BeTrue();
        d.End.Should().Be(d.Start!.Value.AddDays(1));
    }

    [Fact]
    public void The_master_event_wins_over_an_override()
    {
        const string text = "BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\n" +
                            "BEGIN:VEVENT\r\nUID:r1\r\nRECURRENCE-ID:20261203T090000Z\r\nSUMMARY:Moved one\r\nEND:VEVENT\r\n" +
                            "BEGIN:VEVENT\r\nUID:r1\r\nRRULE:FREQ=WEEKLY;BYDAY=WE\r\nSUMMARY:Weekly\r\nDTSTART:20261126T090000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var e = ICalendar.Parse(text)!;
        e.Summary.Should().Be("Weekly");
        e.RecurrenceRule.Should().Be("FREQ=WEEKLY;BYDAY=WE");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a calendar")]
    [InlineData("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nSUMMARY:no uid\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n")]
    [InlineData("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:x\r\nDTSTART:garbage\r\nDURATION:P99999999D\r\nATTENDEE;CN=\"unterminated:mailto:a@b\r\nEND:VEVENT\r\n")]
    public void Broken_input_gives_null_or_a_partial_event_never_an_exception(string text)
    {
        var act = () => ICalendar.Parse(text);
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("PT15M", 15)]
    [InlineData("P1DT2H", 26 * 60)]
    [InlineData("P1W", 7 * 24 * 60)]
    [InlineData("-PT5M", -5)]
    public void Durations(string text, int minutes)
    {
        ICalendar.TryDuration(text, out var span).Should().BeTrue();
        span.Should().Be(TimeSpan.FromMinutes(minutes));
    }

    [Theory]
    [InlineData("P")]
    [InlineData("PT")]
    [InlineData("P1H")]
    [InlineData("PT1D")]
    [InlineData("1H")]
    public void Bad_durations(string text) => ICalendar.TryDuration(text, out _).Should().BeFalse();

    [Theory] // RFC 5545 3.3.10: UNTIL has the value type of DTSTART; a date with a time was refused by strict calendars (BUG-607)
    [InlineData("FREQ=WEEKLY;UNTIL=20261221T235959Z;BYDAY=MO", "RRULE:FREQ=WEEKLY;UNTIL=20261221;BYDAY=MO")]
    [InlineData("FREQ=WEEKLY;UNTIL=20261221", "RRULE:FREQ=WEEKLY;UNTIL=20261221")]
    [InlineData("FREQ=WEEKLY;COUNT=3", "RRULE:FREQ=WEEKLY;COUNT=3")]
    public void All_day_series_ends_with_a_date(string rule, string line)
    {
        var day = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        var e = new CalendarEvent("REQUEST", "u1@bluemail", 0, "Duty", null, null, day, day.AddDays(1), true, "America/New_York", rule, null,
            new CalendarPerson("Lucas", "lucas@acme.test", null, null), [], "CONFIRMED");
        string Written(CalendarEvent x) => ICalendar.Organizer("REQUEST", x, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), DateTimeOffset.UtcNow);
        Written(e).Should().Contain(line + "\r\n");
        Written(e with { AllDay = false }).Should().Contain("RRULE:" + rule + "\r\n");
    }

    [Fact]
    public void Recurring_request_carries_its_zone_and_reads_back_the_same()
    {
        var paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
        var start = new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero); // 09:00 in Paris
        var e = new CalendarEvent("REQUEST", "u1@bluemail", 3, "Weekly; sync", "Room 2", null, start, start.AddMinutes(30), false, "Europe/Paris",
            "FREQ=WEEKLY;COUNT=4", null, new CalendarPerson("Lucas", "lucas@acme.test", null, null),
            [new CalendarPerson("Priya", "priya@acme.test", "NEEDS-ACTION", null)], "CONFIRMED") { ExceptionDates = [start.AddDays(7)] };
        var text = ICalendar.Organizer("REQUEST", e, paris, DateTimeOffset.UtcNow);

        text.Should().Contain("BEGIN:VTIMEZONE").And.Contain("TZID:Europe/Paris").And.Contain("BEGIN:DAYLIGHT")
            .And.Contain("DTSTART;TZID=Europe/Paris:20261207T090000").And.Contain("RRULE:FREQ=WEEKLY;COUNT=4");
        var back = ICalendar.Parse(text)!;
        back.Start.Should().Be(start);
        back.Summary.Should().Be("Weekly; sync");
        back.Sequence.Should().Be(3);
        back.ExceptionDates.Should().Equal(start.AddDays(7));
        back.Attendees.Should().ContainSingle().Which.Address.Should().Be("priya@acme.test");

        // A zone without daylight saving needs only STANDARD; a single event goes in UTC.
        var hanoi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
        ICalendar.VTimeZone(hanoi, start).Should().Contain("TZOFFSETTO:+0700").And.NotContain("BEGIN:DAYLIGHT");
        ICalendar.Organizer("CANCEL", e with { RecurrenceRule = null }, paris, DateTimeOffset.UtcNow)
            .Should().Contain("DTSTART:20261207T080000Z").And.Contain("STATUS:CANCELLED").And.NotContain("VTIMEZONE");
    }

    [Theory]
    [InlineData("Europe/Paris")]
    [InlineData("America/New_York")]
    [InlineData("Australia/Sydney")] // summer time runs over New Year
    [InlineData("Australia/Lord_Howe")] // half an hour
    [InlineData("Asia/Jerusalem")] // the Friday before the last Sunday
    [InlineData("Africa/Cairo")] // until midnight at the end of the last Thursday, which is sometimes 1 November; none from 2015 to 2022
    [InlineData("America/Santiago")]
    [InlineData("America/Nuuk")]
    [InlineData("Africa/Casablanca")] // by the moon: no yearly rule
    [InlineData("Asia/Gaza")]
    [InlineData("Asia/Almaty")] // changed its offset for good in 2024
    [InlineData("Asia/Ho_Chi_Minh")]
    public void The_written_zone_says_the_same_as_the_zone(string id)
    {
        // On Linux a zone's adjustment rules are one summer time each: a series that began in December got winter time only (every
        // summer meeting an hour late for the guests), one that began in July "summer time from every 29 March to every 25 October".
        var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
        foreach (var start in new[] { "2020-02-03", "2026-07-06", "2026-12-07", "2030-01-07" }.Select(d => DateTimeOffset.Parse(d + "T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture)))
        {
            var lines = ICalendar.VTimeZone(zone, start).ToList();
            var onsets = Onsets(lines).OrderBy(o => o.Utc).ToList();
            for (var t = start; t.Year < 2038; t = t.AddDays(1)) // the years the system's tables spell out
            {
                if (onsets.Last(o => o.Utc <= t.UtcDateTime).Offset is var written && written != zone.GetUtcOffset(t))
                {
                    Assert.Fail($"{id} from {start:d}: {t:u} is written as {written}, not {zone.GetUtcOffset(t)}\n{string.Join('\n', lines)}");
                }
            }
        }
    }

    [Fact]
    public void A_zone_is_written_with_the_yearly_rules_every_calendar_reads()
    {
        foreach (var day in new[] { new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 7, 6, 8, 0, 0, TimeSpan.Zero) })
        {
            ICalendar.VTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris"), day).Should().Equal("BEGIN:VTIMEZONE", "TZID:Europe/Paris",
                "BEGIN:DAYLIGHT", "DTSTART:19700329T020000", "RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU", "TZOFFSETFROM:+0100", "TZOFFSETTO:+0200", "END:DAYLIGHT",
                "BEGIN:STANDARD", "DTSTART:19701025T030000", "RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU", "TZOFFSETFROM:+0200", "TZOFFSETTO:+0100", "END:STANDARD",
                "END:VTIMEZONE");
            ICalendar.VTimeZone(TimeZoneInfo.FindSystemTimeZoneById("America/New_York"), day)
                .Should().Contain(["RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=2SU", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=1SU"]);
        }
    }

    /// <summary>What a VTIMEZONE says (RFC 5545 3.6.5), read apart from the code that wrote it: each onset and the offset from then on.</summary>
    private static IEnumerable<(DateTime Utc, TimeSpan Offset)> Onsets(IReadOnlyList<string> lines)
    {
        static TimeSpan Off(string s) => TimeSpan.ParseExact(s[1..], "hhmm", System.Globalization.CultureInfo.InvariantCulture) * (s[0] == '-' ? -1 : 1);
        foreach (var begin in Enumerable.Range(0, lines.Count).Where(i => lines[i] is "BEGIN:STANDARD" or "BEGIN:DAYLIGHT"))
        {
            var part = lines.Skip(begin + 1).TakeWhile(l => !l.StartsWith("END:", StringComparison.Ordinal)).Select(l => l.Split(':', 2)).ToDictionary(l => l[0], l => l[1]);
            var (start, before, after) = (DateTime.ParseExact(part["DTSTART"], "yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture),
                Off(part["TZOFFSETFROM"]), Off(part["TZOFFSETTO"]));
            yield return (start - before, after);
            if (!part.TryGetValue("RRULE", out var text))
            {
                continue;
            }

            var rule = text.Split(';').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            var month = int.Parse(rule["BYMONTH"], System.Globalization.CultureInfo.InvariantCulture);
            (start.Month, start.DayOfWeek.ToString()[..2].ToUpperInvariant()).Should().Be((month, rule["BYDAY"][^2..]), "DTSTART is the rule's first onset");
            for (var year = start.Year; year < 2060; year++)
            {
                var days = Enumerable.Range(1, DateTime.DaysInMonth(year, month)).Select(d => new DateTime(year, month, d))
                    .Where(d => d.DayOfWeek.ToString().StartsWith(rule["BYDAY"][^2..], StringComparison.OrdinalIgnoreCase)).ToList();
                var on = rule["BYDAY"][..^2] switch
                {
                    "" => days.Single(d => rule["BYMONTHDAY"].Split(',').Contains(d.Day.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                    "-1" => days[^1],
                    var n => days[int.Parse(n, System.Globalization.CultureInfo.InvariantCulture) - 1],
                };
                if (year == start.Year)
                {
                    on.Should().Be(start.Date, "DTSTART is the rule's first onset");
                }

                yield return (on + start.TimeOfDay - before, after);
            }
        }
    }

    [Fact]
    public void A_reply_can_carry_the_attendees_note()
    {
        var e = ICalendar.Parse(OutlookRequest)!;
        var reply = ICalendar.Reply(e, new CalendarPerson("Minh", "minh@bluemail.test", null, null), "DECLINED",
            new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero), "Em bận; hẹn tuần sau, nhé");
        reply.Should().Contain(@"COMMENT:Em bận\; hẹn tuần sau\, nhé");
        ICalendar.Reply(e, new CalendarPerson("Minh", "minh@bluemail.test", null, null), "ACCEPTED", DateTimeOffset.UtcNow, "  ").Should().NotContain("COMMENT");
    }

    [Fact]
    public void Reply_has_what_rfc_5546_requires_and_folds_long_lines()
    {
        var e = ICalendar.Parse(OutlookRequest)!;
        var longName = "Nguyễn Đức Minh " + new string('x', 80);
        var reply = ICalendar.Reply(e, new CalendarPerson(longName, "minh@bluemail.test", null, null), "ACCEPTED",
            new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero));

        foreach (var line in reply.Split("\r\n"))
        {
            System.Text.Encoding.UTF8.GetByteCount(line).Should().BeLessThanOrEqualTo(75);
        }

        var back = ICalendar.Parse(reply)!;
        back.Method.Should().Be("REPLY");
        back.Uid.Should().Be(e.Uid);
        back.Sequence.Should().Be(2);
        back.Organizer!.Address.Should().Be("an@doitac.test");
        back.Attendees.Should().ContainSingle().Which.Should().Be(new CalendarPerson(longName, "minh@bluemail.test", "ACCEPTED", null));
        back.Start.Should().Be(e.Start);
        back.Summary.Should().Be(e.Summary);
        reply.Should().Contain("DTSTAMP:20261124T100000Z");
    }

    [Fact]
    public void A_proposal_for_one_meeting_finds_it_by_the_readers_day_and_carries_its_recurrence_id()
    {
        // A daily 23:30 UTC series: in Ho Chi Minh City (UTC+7) each meeting is at 06:30 the next morning.
        var start = new DateTimeOffset(2027, 5, 3, 23, 30, 0, TimeSpan.Zero);
        var e = new CalendarEvent("REQUEST", "series@x", 0, "Sync", null, null, start, start.AddMinutes(30), false, "UTC", "FREQ=DAILY;COUNT=3", null,
            new CalendarPerson("An", "an@doitac.test", null, null), [new CalendarPerson(null, "minh@bluemail.test", "NEEDS-ACTION", null)], null)
        {
            ExceptionDates = [start.AddDays(2)],
        };
        var hcm = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");

        Invites.OccurrenceOn(e, new DateOnly(2027, 5, 5), hcm).Should().Be(start.AddDays(1));
        // The same day means another meeting depending on where it is read.
        Invites.OccurrenceOn(e, new DateOnly(2027, 5, 4), hcm).Should().Be(start);
        Invites.OccurrenceOn(e, new DateOnly(2027, 5, 4), TimeZoneInfo.Utc).Should().Be(start.AddDays(1));
        Invites.OccurrenceOn(e, new DateOnly(2027, 5, 3), hcm).Should().BeNull(); // before the first meeting as seen there
        Invites.OccurrenceOn(e, new DateOnly(2027, 5, 6), hcm).Should().BeNull(); // removed with EXDATE
        Invites.OccurrenceOn(e with { RecurrenceRule = null }, new DateOnly(2027, 5, 4), hcm).Should().BeNull();

        var counter = ICalendar.Counter(e with { RecurrenceAt = start.AddDays(1) }, new CalendarPerson(null, "minh@bluemail.test", "TENTATIVE", null), "TENTATIVE",
            start.AddDays(1).AddHours(3), start.AddDays(1).AddHours(4), start);
        counter.Should().Contain("RECURRENCE-ID:20270504T233000Z").And.NotContain("RRULE");
        ICalendar.Parse(counter)!.RecurrenceAt.Should().Be(start.AddDays(1));
        Invites.SplitUid("series@x", start.AddDays(1)).Should().Be("series@x-20270504T233000Z");
        Invites.SplitUid(new string('u', 255), start).Length.Should().Be(255);

        // The organizer turns the proposal down (RFC 5546 3.2.8): same UID and RECURRENCE-ID, the proposer, no times.
        var parsedCounter = ICalendar.Parse(counter)! with { Organizer = new CalendarPerson("Lan", "lan@bluemail.test", null, null) };
        var decline = ICalendar.DeclineCounter(parsedCounter, new CalendarPerson("Minh", "minh@bluemail.test", null, null), start, "Chiều; kín lịch");
        decline.Should().Contain("METHOD:DECLINECOUNTER").And.Contain("RECURRENCE-ID:20270504T233000Z").And.Contain("ATTENDEE;CN=\"Minh\":mailto:minh@bluemail.test")
            .And.Contain("ORGANIZER;CN=\"Lan\":mailto:lan@bluemail.test").And.Contain("COMMENT:Chiều\\; kín lịch").And.NotContain("DTSTART").And.NotContain("SUMMARY");
        var back = ICalendar.Parse(decline)!;
        back.Method.Should().Be("DECLINECOUNTER");
        back.Uid.Should().Be(parsedCounter.Uid);
        back.Attendees.Single().Address.Should().Be("minh@bluemail.test");
    }

    [Theory]
    [InlineData("DTSTART;TZID=Asia/Ho_Chi_Minh:00010101T000000")] // before year 1 in UTC
    [InlineData("DTSTART;TZID=America/New_York:99991231T235959")] // after year 9999 in UTC
    [InlineData("DTSTART:99991231T235959Z\nDURATION:P1D")]
    [InlineData("DTSTART;VALUE=DATE:99991231")] // a day long, without an end
    [InlineData("DTSTART:20270301T090000Z\nDURATION:P999999W")]
    [InlineData("DTSTART;TZID=Odd:20270301T090000")] // an offset no zone has
    [InlineData("DTSTART:20270301T090000Z\nEXDATE;TZID=Asia/Ho_Chi_Minh:00010101T000000")]
    [InlineData("DTSTART:20270301T090000Z\nRECURRENCE-ID;TZID=Asia/Ho_Chi_Minh:00010101T000000")]
    public void A_time_outside_the_calendar_does_not_break_the_invitation(string times)
    {
        var ics = "BEGIN:VCALENDAR\nMETHOD:REQUEST\nBEGIN:VTIMEZONE\nTZID:Odd\nBEGIN:STANDARD\nTZOFFSETTO:+2359\nEND:STANDARD\nEND:VTIMEZONE\n"
            + "BEGIN:VEVENT\nUID:odd@x.test\nSUMMARY:Họp\n" + times + "\nEND:VEVENT\nEND:VCALENDAR\n";
        ICalendar.Parse(ics)!.Summary.Should().Be("Họp");
        var card = () => BlueMail.Mime.CalendarInvite.Parse(ics);
        card.Should().NotThrow();
    }

    [Fact]
    public void Times_taken_out_of_a_series_move_with_it()
    {
        // BUG-721
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        DateTimeOffset At(int month, int day, int hour) { var t = new DateTime(2027, month, day, hour, 0, 0); return new DateTimeOffset(t, berlin.GetUtcOffset(t)); }
        List<DateTimeOffset> Carry(DateTimeOffset was, DateTimeOffset now, string rule, params DateTimeOffset[] outside) =>
            Recurrence.CarryExceptions(outside, was, berlin, now, RecurrenceRule.Parse(rule)!, berlin);

        // Across the change to summer time (28 March).
        Carry(At(3, 1, 9), At(3, 1, 10), "FREQ=WEEKLY;BYDAY=MO", At(3, 15, 9), At(4, 5, 9)).Should().Equal(At(3, 15, 10), At(4, 5, 10));
        // Mondays became Tuesdays.
        Carry(At(3, 1, 9), At(3, 2, 9), "FREQ=WEEKLY;BYDAY=TU", At(3, 15, 9)).Should().Equal(At(3, 16, 9));
        // Every day, from a day later: the day itself stays out.
        Carry(At(3, 1, 9), At(3, 2, 11), "FREQ=DAILY", At(3, 15, 9)).Should().Equal(At(3, 15, 11));
        // Nothing on or near that day any more: as it was.
        Carry(At(3, 1, 9), At(3, 1, 10), "FREQ=YEARLY", At(3, 15, 9)).Should().Equal(At(3, 15, 9));
    }

    [Fact]
    public void A_series_until_the_last_day_there_is_has_no_end()
    {
        // Some programs write "for ever" this way.
        var rule = RecurrenceRule.Parse("FREQ=WEEKLY;UNTIL=99991231")!;
        var start = new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);
        Recurrence.Expand(start, TimeSpan.FromHours(1), rule, TimeZoneInfo.Utc, start, start.AddDays(28)).Should().HaveCount(4);
    }

    [Fact]
    public void A_series_is_written_with_its_meetings_that_were_changed_on_their_own()
    {
        // BUG-1027
        var start = new DateTimeOffset(2028, 2, 7, 2, 0, 0, TimeSpan.Zero);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
        CalendarEvent Event(DateTimeOffset at, string? rule) => new("REQUEST", "s@x", 3, "Weekly", null, null, at, at.AddHours(1), false, zone.Id, rule, null,
            new CalendarPerson(null, "o@x.test", null, null), [new CalendarPerson(null, "g@x.test", "ACCEPTED", null)], "CONFIRMED");
        var changed = Event(start.AddDays(7).AddHours(5), null) with { Summary = "Moved", RecurrenceAt = start.AddDays(7) };
        var text = ICalendar.Organizer("REQUEST", Event(start, "FREQ=WEEKLY;COUNT=3") with { Overrides = [changed] }, zone, start);
        text.Should().Contain("RECURRENCE-ID;TZID=Asia/Ho_Chi_Minh:20280214T090000");
        var read = ICalendar.Parse(text)!;
        (read.Summary, read.RecurrenceAt).Should().Be(("Weekly", null));
        var one = read.Overrides.Should().ContainSingle().Subject;
        (one.Summary, one.RecurrenceAt, one.Start).Should().Be(("Moved", start.AddDays(7), start.AddDays(7).AddHours(5)));

        // Alone, and of a series of whole days.
        ICalendar.Parse(ICalendar.Organizer("CANCEL", changed, zone, start))!.RecurrenceAt.Should().Be(start.AddDays(7));
        ICalendar.Organizer("REQUEST", changed with { RecurrenceAt = new DateTimeOffset(2028, 2, 14, 0, 0, 0, TimeSpan.Zero), RecurrenceIsDate = true }, zone, start)
            .Should().Contain("RECURRENCE-ID;VALUE=DATE:20280214\r\n");
        Invites.SplitOf(Invites.SplitUid("s@x", start)).Should().Be(("s@x", start));
        Invites.SplitOf("s@x").Should().BeNull();
    }
}
