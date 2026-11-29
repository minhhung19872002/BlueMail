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

