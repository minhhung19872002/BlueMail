using System.Text;
using BlueMail.MailStore;
using BlueMail.Mime;

namespace BlueMail.UnitTests.Mail;

public class VotingTests
{
    private static MessageFacts Facts(string raw)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        return MessageFacts.Extract(MimeMessage.Parse(stream), stream);
    }

    [Fact]
    public void Options_are_cleaned_and_bounded()
    {
        Voting.Normalize([" Approve ", "Reject", "approve", "", "a;b", "Hỏi: lại", new string('x', 60), "4", "5", "6"])
            .Should().Equal("Approve", "Reject", "ab", "Hỏi lại", new string('x', 40), "4");
        Voting.Normalize(["Only one"]).Should().BeNull("a vote needs a choice");
        Voting.Normalize(null).Should().BeNull();
        Voting.Format(["Có", "Không"]).Should().Be("Có;Không");
    }

    [Fact]
    public void The_header_is_read_back_including_encoded_words()
    {
        var plain = Facts("From: a@x.test\r\nTo: b@x.test\r\nSubject: Duyệt\r\nX-BlueMail-Voting: Approve;Reject\r\n\r\nBody\r\n");
        plain.VotingOptions.Should().Equal("Approve", "Reject");

        var encoded = EncodedWords.Encode("Đồng ý;Từ chối");
        Facts($"From: a@x.test\r\nSubject: x\r\nX-BlueMail-Voting: {encoded}\r\n\r\nBody\r\n").VotingOptions.Should().Equal("Đồng ý", "Từ chối");

        Facts("From: a@x.test\r\nSubject: x\r\n\r\nBody\r\n").VotingOptions.Should().BeNull();
    }
}

public class QuoteHeaderTests
{
    private static MessageView Message() => new(Guid.NewGuid(), Guid.NewGuid(), "a@x", "Kế hoạch <quý>", new AddressDto("Phạm Thu Hoa", "hoa@x.test"),
        [new AddressDto(null, "minh@x.test")], [new AddressDto("Lan", "lan@x.test")], [], new DateTimeOffset(2026, 11, 29, 14, 32, 0, TimeSpan.Zero),
        DateTimeOffset.UtcNow, 10, null, true, false, false, false, [], [], null, null, null, null, 1);

    [Fact]
    public void Outlook_reply_header_is_in_the_users_language_and_time_zone()
    {
        var vi = BlueMail.Application.Features.Sending.ComposeFromMessageHandler.QuoteHeader(Message(), new System.Globalization.CultureInfo("vi"),
            TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"));
        vi.Should().Contain("<b>Từ:</b> Phạm Thu Hoa &lt;hoa@x.test&gt;").And.Contain("<b>Tới:</b> minh@x.test")
            .And.Contain("<b>Cc:</b> Lan &lt;lan@x.test&gt;").And.Contain("<b>Chủ đề:</b> Kế hoạch &lt;quý&gt;").And.Contain("21:32").And.Contain("2026");

        var en = BlueMail.Application.Features.Sending.ComposeFromMessageHandler.QuoteHeader(Message(), new System.Globalization.CultureInfo("en-US"), TimeZoneInfo.Utc);
        en.Should().Contain("<b>From:</b>").And.Contain("<b>Sent:</b> Sunday, November 29, 2026 2:32 PM").And.Contain("<b>Subject:</b>");
    }
}

public class SensitivityAndExpiryTests
{
    private static MessageFacts Facts(string raw)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        return MessageFacts.Extract(MimeMessage.Parse(stream), stream);
    }

    [Theory]
    [InlineData("Company-Confidential", "confidential")]
    [InlineData(" private ", "private")]
    [InlineData("Personal", "personal")]
    [InlineData("Normal", null)]
    [InlineData("whatever", null)]
    public void Sensitivity_is_read_from_the_header(string header, string? expected) =>
        Facts($"From: a@x.test\r\nTo: b@x.test\r\nSubject: s\r\nSensitivity: {header}\r\n\r\nBody\r\n").Sensitivity.Should().Be(expected);

    [Fact]
    public void Expiry_comes_from_expires_or_the_older_expiry_date()
    {
        Facts("From: a@x.test\r\nSubject: s\r\nExpires: Tue, 01 Dec 2026 09:00:00 +0700\r\n\r\nB\r\n").ExpiresAt
            .Should().Be(new DateTimeOffset(2026, 12, 1, 2, 0, 0, TimeSpan.Zero));
        Facts("From: a@x.test\r\nSubject: s\r\nExpiry-Date: Tue, 01 Dec 2026 09:00:00 +0000\r\n\r\nB\r\n").ExpiresAt.Should().NotBeNull();
        Facts("From: a@x.test\r\nSubject: s\r\n\r\nB\r\n").ExpiresAt.Should().BeNull();
    }

    [Fact]
    public void A_flag_request_and_its_reply_by_date_are_read()
    {
        var f = Facts("From: a@x.test\r\nSubject: s\r\nX-Message-Flag:  Follow up \r\nReply-By: Fri, 04 Dec 2026 17:00:00 +0700\r\n\r\nB\r\n");
        f.FlagRequest.Should().Be("Follow up");
        f.ReplyBy.Should().Be(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
        Facts("From: a@x.test\r\nSubject: s\r\nX-Message-Flag: \r\n\r\nB\r\n").FlagRequest.Should().BeNull();
        MessageFacts.FlagRequestText(new string('x', 300)).Should().HaveLength(100);
    }

    [Fact]
    public void Written_values_are_what_outlook_reads() =>
        new[] { MessageSensitivity.Header("confidential"), MessageSensitivity.Header("private"), MessageSensitivity.Header("normal") }
            .Should().Equal("Company-Confidential", "Private", null);
}

public class TaskRecurrenceTests
{
    [Theory]
    [InlineData("2026-12-04", "DAILY", "2026-12-05")]
    [InlineData("2026-12-04", "WEEKDAYS", "2026-12-07")]
    [InlineData("2026-12-05", "WEEKDAYS", "2026-12-07")]
    [InlineData("2026-12-06", "WEEKDAYS", "2026-12-07")]
    [InlineData("2026-12-07", "WEEKDAYS", "2026-12-08")]
    [InlineData("2026-12-04", "WEEKLY", "2026-12-11")]
    [InlineData("2026-01-31", "MONTHLY", "2026-02-28")]
    [InlineData("2028-02-29", "YEARLY", "2029-02-28")]
    [InlineData("2026-12-04", "DAILY;INTERVAL=3", "2026-12-07")]
    [InlineData("2026-12-02", "WEEKLY;INTERVAL=2;BYDAY=MO,WE,FR", "2026-12-04")]
    [InlineData("2026-12-04", "WEEKLY;INTERVAL=2;BYDAY=MO,WE,FR", "2026-12-14")]
    [InlineData("2026-12-06", "WEEKLY;BYDAY=MO,SU", "2026-12-07")]
    [InlineData("2026-12-04", "MONTHLY;INTERVAL=3", "2027-03-04")]
    [InlineData("2026-12-04", "YEARLY;INTERVAL=2;UNTIL=2030-01-01", "2028-12-04")]
    [InlineData("2026-12-14", "MONTHLY;BYDAY=2MO", "2027-01-11")]
    [InlineData("2026-12-25", "MONTHLY;BYDAY=-1FR", "2027-01-29")]
    [InlineData("2026-11-30", "MONTHLY;INTERVAL=3;BYDAY=-1FR", "2027-02-26")]
    [InlineData("2026-12-01", "MONTHLY;BYDAY=1TU", "2027-01-05")]
    public void Next_due_date_follows_the_rule(string due, string rule, string expected) =>
        BlueMail.Application.Features.Calendar.TaskRecurrence.Next(DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture), rule)
            .Should().Be(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void A_counted_series_hands_one_less_to_each_next_task_and_stops_after_the_last()
    {
        var r = BlueMail.Application.Features.Calendar.TaskRecurrence.Following("WEEKLY;COUNT=3");
        r.Should().Be("WEEKLY;COUNT=2");
        BlueMail.Application.Features.Calendar.TaskRecurrence.Following(r).Should().Be("WEEKLY;COUNT=1");
        BlueMail.Application.Features.Calendar.TaskRecurrence.Next(new DateOnly(2026, 12, 4), "WEEKLY;COUNT=2").Should().Be(new DateOnly(2026, 12, 11));
        BlueMail.Application.Features.Calendar.TaskRecurrence.Next(new DateOnly(2026, 12, 4), "WEEKLY;COUNT=1").Should().BeNull();
        BlueMail.Application.Features.Calendar.TaskRecurrence.Following("MONTHLY").Should().Be("MONTHLY");
    }

    [Theory]
    [InlineData("2027-01-31", "MONTHLY", "2027-02-28,2027-03-31,2027-04-30,2027-05-31")]
    [InlineData("2027-01-30", "MONTHLY;COUNT=4", "2027-02-28,2027-03-30,2027-04-30")]
    [InlineData("2028-02-29", "YEARLY", "2029-02-28,2030-02-28,2031-02-28,2032-02-29")]
    [InlineData("2027-01-15", "MONTHLY", "2027-02-15,2027-03-15")]
    public void A_task_on_the_last_days_of_a_month_comes_back_to_its_day(string first, string rule, string expected)
    {
        // BUG-675: the next task was counted from the one before it, so "every 31st" stayed on the 28th after one February.
        var due = DateOnly.Parse(first, System.Globalization.CultureInfo.InvariantCulture);
        foreach (var day in expected.Split(','))
        {
            var next = BlueMail.Application.Features.Calendar.TaskRecurrence.Next(due, rule);
            rule = BlueMail.Application.Features.Calendar.TaskRecurrence.Following(rule, due);
            due = next!.Value;
            due.Should().Be(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Theory]
    [InlineData("MONTHLY;DAY=31", "2027-02-28", "MONTHLY;DAY=31")]
    [InlineData("MONTHLY;DAY=31", "2027-02-27", "MONTHLY")] // the person moved it: from now on that day
    [InlineData("MONTHLY;INTERVAL=2;DAY=30", "2027-03-31", "MONTHLY;INTERVAL=2")]
    public void Moving_the_task_gives_the_series_its_new_day(string rule, string due, string expected) =>
        BlueMail.Application.Features.Calendar.TaskRecurrence.Stored(rule, DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture)).Should().Be(expected);

    [Fact]
    public void Regenerating_counts_from_the_completion_day()
    {
        var done = new DateOnly(2026, 12, 10);
        BlueMail.Application.Features.Calendar.TaskRecurrence.Next(new DateOnly(2026, 12, 4), "DAILY;INTERVAL=3;FROM=COMPLETION", done).Should().Be(new DateOnly(2026, 12, 13));
        BlueMail.Application.Features.Calendar.TaskRecurrence.Next(new DateOnly(2026, 12, 4), "DAILY;INTERVAL=3", done).Should().Be(new DateOnly(2026, 12, 7));
    }

    [Fact]
    public void A_series_ends_after_its_end_date() =>
        BlueMail.Application.Features.Calendar.TaskRecurrence.Next(new DateOnly(2026, 12, 28), "WEEKLY;UNTIL=2027-01-03").Should().BeNull();

    [Theory]
    [InlineData("WEEKLY;BYDAY=WE,MO", "WEEKLY;BYDAY=MO,WE")]
    [InlineData("WEEKLY;BYDAY=MO,TU,WE,TH,FR", "WEEKDAYS")]
    [InlineData("DAILY;INTERVAL=1", "DAILY")]
    [InlineData("MONTHLY;UNTIL=2027-06-30;INTERVAL=2", "MONTHLY;INTERVAL=2;UNTIL=2027-06-30")]
    [InlineData("DAILY;BYDAY=MO", null)]
    [InlineData("WEEKLY;INTERVAL=0", null)]
    [InlineData("WEEKLY;INTERVAL=100", null)]
    [InlineData("WEEKLY;BYDAY=MO,MO", null)]
    [InlineData("WEEKLY;INTERVAL=2;INTERVAL=3", null)]
    [InlineData("HOURLY", null)]
    [InlineData("WEEKLY;COUNT=5;INTERVAL=2", "WEEKLY;INTERVAL=2;COUNT=5")]
    [InlineData("DAILY;COUNT=1", "DAILY;COUNT=1")]
    [InlineData("DAILY;COUNT=0", null)]
    [InlineData("DAILY;COUNT=1000", null)]
    [InlineData("DAILY;COUNT=3;UNTIL=2027-01-01", null)]
    [InlineData("WEEKLY;FROM=COMPLETION", "WEEKLY;FROM=COMPLETION")]
    [InlineData("WEEKLY;FROM=COMPLETION;BYDAY=MO", null)]
    [InlineData("WEEKLY;FROM=DUE", null)]
    [InlineData("MONTHLY;BYDAY=2MO", "MONTHLY;BYDAY=2MO")]
    [InlineData("MONTHLY;BYDAY=-1FR;INTERVAL=3", "MONTHLY;INTERVAL=3;BYDAY=-1FR")]
    [InlineData("MONTHLY;BYDAY=5MO", null)]
    [InlineData("MONTHLY;BYDAY=MO", null)]
    [InlineData("MONTHLY;BYDAY=2MO,3TU", null)]
    [InlineData("YEARLY;BYDAY=2MO", null)]
    [InlineData("WEEKLY;UNTIL=2027-13-01", null)]
    [InlineData("MONTHLY;DAY=31;COUNT=3", "MONTHLY;COUNT=3;DAY=31")]
    [InlineData("MONTHLY;DAY=28", null)]
    [InlineData("MONTHLY;DAY=32", null)]
    [InlineData("WEEKLY;DAY=31", null)]
    [InlineData("MONTHLY;BYDAY=2MO;DAY=31", null)]
    public void Rules_have_one_stored_form_and_bad_ones_are_refused(string text, string? stored) =>
        BlueMail.Application.Features.Calendar.TaskRecurrence.Parse(text)?.ToString().Should().Be(stored);

    [Fact]
    public void Reminders_of_repeating_tasks_keep_their_time_of_day()
    {
        // BUG-709: 9:00 in Berlin on 23 March (UTC+1); a week later it is summer time (UTC+2).
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        BlueMail.Application.Features.Calendar.TaskRecurrence.SameTime(new DateTimeOffset(2026, 3, 23, 8, 0, 0, TimeSpan.Zero), 7, berlin)
            .Should().Be(new DateTimeOffset(2026, 3, 30, 7, 0, 0, TimeSpan.Zero));
    }
}
