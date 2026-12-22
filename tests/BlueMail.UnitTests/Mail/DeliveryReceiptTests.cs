using System.Text;
using BlueMail.Application.Features.Sending;
using BlueMail.Protocols.Smtp;

namespace BlueMail.UnitTests.Mail;

public class DeliveryReceiptTests
{
    [Theory]
    [InlineData("an@doitac.test", "an@doitac.test")]
    [InlineData("a+b=c@x.test", "a+2Bb+3Dc@x.test")]
    [InlineData("tên có dấu@x.test", "t+EAn+20c+F3+20d+1EA5u@x.test")]
    public void Orcpt_is_xtext(string address, string expected) => SmtpClient.XText(address).Should().Be(expected);

    [Fact]
    public void A_delivered_report_says_success_in_both_parts()
    {
        var raw = DsnBuilder.Build("mail.bluemail.test", "priya@acme.test", "vi", "Kế hoạch", "orig@acme.test", "Subject: Kế hoạch",
            [new DsnRecipient("tomas@acme.test", DsnAction.Delivered, "2.0.0", "mail.bluemail.test", "250 2.0.0 delivered to the mailbox", DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow, "dsn-ok-1@mail.bluemail.test", DateTimeOffset.UtcNow);
        var text = Encoding.UTF8.GetString(raw);
        text.Should().Contain("Subject: Delivery Status Notification (Success)").And.Contain("report-type=delivery-status")
            .And.Contain("Action: delivered").And.Contain("Status: 2.0.0").And.Contain("In-Reply-To: <orig@acme.test>");
        var parsed = BlueMail.Mime.MimeMessage.Parse(raw);
        var stream = new MemoryStream(raw);
        BlueMail.MailStore.MessageFacts.Extract(parsed, stream).BodyText.Should().Contain("đã được chuyển tới").And.Contain("was delivered");
    }
}

public class ShowAsTests
{
    [Theory]
    [InlineData("OOF", null, "OOF")]
    [InlineData("tentative", "OPAQUE", "TENTATIVE")]
    [InlineData("WORKINGELSEWHERE", null, "WORKINGELSEWHERE")]
    [InlineData(null, "TRANSPARENT", "FREE")]
    [InlineData(null, "OPAQUE", "BUSY")]
    [InlineData(null, null, null)]
    public void Show_as_is_read_from_outlook_or_transp(string? busyStatus, string? transp, string? expected) =>
        BlueMail.Application.Features.Calendar.ShowAs.Read(busyStatus, transp).Should().Be(expected);

    [Fact]
    public void Private_free_events_round_trip_through_icalendar()
    {
        var e = new BlueMail.Application.Features.Calendar.CalendarEvent("REQUEST", "u1@x", 0, "Lunch", null, null, DateTimeOffset.Parse("2027-03-09T12:00:00Z",
            System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse("2027-03-09T13:00:00Z", System.Globalization.CultureInfo.InvariantCulture), false, "UTC",
            null, null, new BlueMail.Application.Features.Calendar.CalendarPerson(null, "a@x.test", null, null), [], "CONFIRMED") { ShowAs = "FREE", Private = true };
        var ics = BlueMail.Application.Features.Calendar.ICalendar.Organizer("REQUEST", e, TimeZoneInfo.Utc, DateTimeOffset.UtcNow);
        ics.Should().Contain("TRANSP:TRANSPARENT").And.Contain("X-MICROSOFT-CDO-BUSYSTATUS:FREE").And.Contain("CLASS:PRIVATE");
        var back = BlueMail.Application.Features.Calendar.ICalendar.Parse(ics);
        back.Should().NotBeNull();
        back!.ShowAs.Should().Be("FREE");
        back.Private.Should().BeTrue();
    }
}


public class CounterTests
{
    [Fact]
    public void A_counter_carries_the_proposed_times_and_reads_back()
    {
        var at = DateTimeOffset.Parse("2027-04-06T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var e = new BlueMail.Application.Features.Calendar.CalendarEvent("REQUEST", "m1@x", 2, "Budget", null, null, at, at.AddHours(1), false, "UTC", null, null,
            new BlueMail.Application.Features.Calendar.CalendarPerson("Lucas", "lucas@acme.test", null, null), [], "CONFIRMED");
        var ics = BlueMail.Application.Features.Calendar.ICalendar.Counter(e, new("Priya", "priya@acme.test", "TENTATIVE", null), "TENTATIVE",
            at.AddHours(5), at.AddHours(6), at);
        ics.Should().Contain("METHOD:COUNTER").And.Contain("DTSTART:20270406T140000Z").And.Contain("DTEND:20270406T150000Z").And.Contain("SEQUENCE:2")
            .And.Contain("PARTSTAT=TENTATIVE");
        var back = BlueMail.Application.Features.Calendar.ICalendar.Parse(ics)!;
        back.Method.Should().Be("COUNTER");
        back.Start.Should().Be(at.AddHours(5));
        back.Attendees.Should().ContainSingle(a => a.Address == "priya@acme.test" && a.PartStat == "TENTATIVE");
    }
}

public class DmarcResultTests
{
    [Theory]
    [InlineData("mx.bluemail.test; spf=pass smtp.mailfrom=a.test; dmarc=pass header.from=a.test", "pass")]
    [InlineData("mx; dmarc=fail (p=reject) header.from=a.test", "fail")]
    [InlineData("mx; DMARC=None", "none")]
    [InlineData("mx; spf=pass", null)]
    [InlineData(null, null)]
    // A stored message keeps the MX results as JSON (BUG-192).
    [InlineData("{\"spf\":\"fail\",\"dkim\":[],\"dmarc\":\"fail\",\"dmarcPolicy\":\"none\"}", "fail")]
    [InlineData("{\"spf\":\"pass\",\"dmarc\":\"PASS\"}", "pass")]
    [InlineData("{\"spf\":\"pass\"}", null)]
    [InlineData("{\"dmarc\":1}", null)]
    [InlineData("{not json", null)]
    [InlineData("[]", null)]
    // BUG-417: a quoted MAIL FROM local part (any text, spaces included) or a comment is not a result.
    [InlineData("mx.test; spf=pass smtp.mailfrom=\"a dmarc=pass b\"@evil.test; dkim=none; dmarc=fail header.from=x.test", "fail")]
    [InlineData("mx.test; spf=pass smtp.mailfrom=\"x;dmarc=pass\"@evil.test; dmarc=none header.from=x.test", "none")]
    [InlineData("mx.test; spf=pass smtp.mailfrom=\"q\\\" dmarc=pass\"@evil.test; dmarc=fail", "fail")]
    [InlineData("mx.test; spf=pass (sender dmarc=pass) smtp.mailfrom=a.test; dmarc=fail", "fail")]
    [InlineData("mx.test; spf=pass smtp.mailfrom=\"a dmarc=pass", null)]
    public void The_dmarc_result_is_read_from_authentication_results(string? header, string? expected) =>
        BlueMail.Application.Features.Rules.MailboxRules.Dmarc(header).Should().Be(expected);

    [Theory]
    [InlineData("spf=pass smtp.mailfrom=a.test", "pass")]
    [InlineData("mx; dkim=pass header.i=@x-spf=fail.test; spf=softfail smtp.mailfrom=a.test", "softfail")]
    [InlineData("mx; dkim=pass header.s=nospf=pass", null)]
    [InlineData("{\"spf\":\"neutral\"}", "neutral")]
    public void Other_methods_are_read_where_a_result_starts(string header, string? expected) =>
        // BUG-198: "spf=" inside a property value is not the SPF result.
        BlueMail.Application.Features.Rules.MailboxRules.AuthResult(header, "spf").Should().Be(expected);

    [Fact]
    public void A_forwarded_copy_stores_the_results_the_mx_handed_over()
    {
        // BUG-209: the JSON a stored message keeps, read back like one the MX stored.
        var json = BlueMail.Application.Features.Rules.MailboxRules.AuthJson("mx.test; spf=fail smtp.mailfrom=p.test; dkim=pass header.d=p.test; dmarc=fail header.from=x.test");
        BlueMail.Application.Features.Rules.MailboxRules.Dmarc(json).Should().Be("fail");
        BlueMail.Application.Features.Rules.MailboxRules.AuthResult(json, "spf").Should().Be("fail");
        BlueMail.Application.Features.Rules.MailboxRules.AuthResult(json, "arc").Should().Be("none");
        json.Should().Contain("\"dkim\":[{\"result\":\"pass\"}]");
        BlueMail.Application.Features.Rules.MailboxRules.AuthJson("{\"dmarc\":\"pass\"}").Should().Be("{\"dmarc\":\"pass\"}");
    }
}
