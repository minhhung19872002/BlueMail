using System.Text;
using BlueMail.MailStore;
using BlueMail.Mime;
using FluentAssertions;

namespace BlueMail.UnitTests.Mime;

/// <summary>What of a message is its text and what is a file (RFC 8621 4.1.4): nothing a sender put in may stay unseen (BUG-669, BUG-670).</summary>
public sealed class MessageLayoutTests
{
    private static MessageFacts Facts(string type, params string[] parts)
    {
        var raw = Encoding.UTF8.GetBytes(Message(type, parts));
        return MessageFacts.Extract(MimeMessage.Parse(raw), new MemoryStream(raw));
    }

    private static string Message(string type, params string[] parts) =>
        ("From: an@a.test\nSubject: x\nMIME-Version: 1.0\n" + Multi(type, "b1", parts)).ReplaceLineEndings("\r\n");

    private static string Multi(string type, string boundary, params string[] parts) =>
        $"Content-Type: multipart/{type}; boundary={boundary}\n\n" + string.Concat(parts.Select(p => $"--{boundary}\n{p}\n")) + $"--{boundary}--\n";

    private static string Part(string headers, string body) => headers + "\n\n" + body;

    private static string Plain(string text) => Part("Content-Type: text/plain; charset=utf-8", text);

    private static string Html(string html) => Part("Content-Type: text/html; charset=utf-8", html);

    private const string Pdf = "Content-Type: application/pdf; name=report.pdf\nContent-Disposition: inline; filename=report.pdf\n\n%PDF-1.4";
    private const string Photo = "Content-Type: image/jpeg; name=IMG_1.jpg\nContent-Disposition: inline; filename=IMG_1.jpg\nContent-Id: <A1@phone>\n\njpg";

    [Fact]
    public void A_file_marked_inline_is_still_a_file_of_the_message()
    {
        var facts = Facts("mixed", Plain("Photo and report"), Photo, Pdf);
        facts.HasAttachments.Should().BeTrue();
        facts.Attachments.Where(a => !a.Inline).Select(a => a.FileName).Should().Equal("IMG_1.jpg", "report.pdf");
    }

    [Fact]
    public void Only_a_picture_the_html_shows_is_part_of_the_text()
    {
        var facts = Facts("related", Html("<p>Hi <img src=\"cid:A1%40phone\"></p>"), Photo, Photo.Replace("A1", "B2", StringComparison.Ordinal).Replace("IMG_1", "IMG_2", StringComparison.Ordinal));
        facts.Attachments.Should().HaveCount(2);
        facts.Attachments.Single(a => a.Inline).ContentId.Should().Be("A1@phone");
        facts.Attachments.Single(a => !a.Inline).FileName.Should().Be("IMG_2.jpg");
    }

    [Fact]
    public void Text_after_a_file_belongs_to_the_message()
    {
        var facts = Facts("mixed", Plain("before the picture"), Photo, Plain("after the picture"));
        facts.BodyText.Should().Contain("before the picture").And.Contain("after the picture");
    }

    [Fact]
    public void Apple_mail_with_a_file_between_two_texts()
    {
        var facts = Facts("alternative", Plain("plain version"), Multi("mixed", "b2", Html("<p>one</p>"), Pdf, Html("<p>two</p>")));
        facts.Attachments.Should().ContainSingle(a => !a.Inline).Which.FileName.Should().Be("report.pdf");
        facts.BodyText.Trim().Should().Be("plain version");
    }

    [Fact]
    public void All_texts_are_shown_as_html_when_one_of_them_is()
    {
        var raw = Encoding.UTF8.GetBytes(Message("mixed", Html("<p>one</p>"), Pdf, Plain("a <b> c"), Html("<p>two</p>")));
        var m = MimeMessage.Parse(raw);
        var html = m.Layout.BodyHtml(new MemoryStream(raw), 1 << 20)!;
        html.Should().Contain("<p>one</p>").And.Contain("a &lt;b&gt; c").And.Contain("<p>two</p>");
        html.IndexOf("one", StringComparison.Ordinal).Should().BeLessThan(html.IndexOf("two", StringComparison.Ordinal));
        m.HasFiles(new MemoryStream(raw)).Should().BeTrue();
        var plain = Encoding.UTF8.GetBytes(Message("mixed", Plain("one"), Plain("two")));
        MimeMessage.Parse(plain).Layout.BodyHtml(new MemoryStream(plain), 1 << 20).Should().BeNull();
    }

    [Fact]
    public void Very_many_text_parts_are_neither_joined_without_end_nor_hidden()
    {
        var raw = Encoding.UTF8.GetBytes(Message("mixed", [.. Enumerable.Range(0, 400).Select(i => Plain("part " + i))]));
        var layout = MimeMessage.Parse(raw).Layout;
        layout.Text.Should().HaveCount(MessageLayout.MaxTextParts);
        layout.Files(new MemoryStream(raw), 1 << 20).Should().HaveCount(400 - MessageLayout.MaxTextParts);
    }

    [Fact]
    public void A_named_text_after_the_message_is_a_file_and_an_invitation_beside_the_text_is_not()
    {
        Facts("mixed", Plain("see the table"), Part("Content-Type: text/csv; name=data.csv", "a,b"), Part("Content-Type: text/plain; name=notes.txt", "notes"))
            .Attachments.Select(a => a.FileName).Should().Equal("data.csv", "notes.txt");
        Facts("alternative", Plain("Meeting"), Part("Content-Type: text/calendar; method=REQUEST; charset=utf-8", "BEGIN:VCALENDAR")).Attachments.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Content-Type: text/csv")]
    [InlineData("Content-Type: text/markdown")]
    [InlineData("Content-Type: text/x-patch\nContent-Disposition: inline")]
    [InlineData("Content-Type: font/woff2")]
    [InlineData("Content-Type: message/rfc822\nContent-Transfer-Encoding: base64")]
    public void A_part_without_a_name_is_a_file_too(string headers)
    {
        Facts("mixed", Plain("see below"), Part(headers, "YSxi")).Attachments.Should().ContainSingle().Which.Inline.Should().BeFalse();
    }

    [Fact]
    public void Other_forms_of_the_text_and_the_parts_of_a_report_for_programs_are_no_files()
    {
        Facts("alternative", Plain("*text*"), Part("Content-Type: text/markdown", "*text*"), Html("<b>text</b>")).Attachments.Should().BeEmpty();
        Facts("report", Plain("could not be delivered"), Part("Content-Type: message/delivery-status", "Reporting-MTA: dns;a.test"),
            Part("Content-Type: text/rfc822-headers", "Subject: x")).Attachments.Should().BeEmpty();
        Facts("report", Plain("was read"), Part("Content-Type: message/disposition-notification", "Disposition: x; displayed")).Attachments.Should().BeEmpty();
    }

    [Theory]
    [InlineData("multipart/mixed")] // no boundary parameter
    [InlineData("multipart/alternative; boundary=never-seen")]
    public void A_multipart_that_cannot_be_taken_apart_is_shown_as_text(string type)
    {
        var raw = Encoding.UTF8.GetBytes($"From: an@a.test\r\nMIME-Version: 1.0\r\nContent-Type: {type}\r\n\r\nHello Lan,\r\nsee you.\r\n");
        MessageFacts.Extract(MimeMessage.Parse(raw), new MemoryStream(raw)).BodyText.Trim().Should().Be("Hello Lan,\nsee you.");
    }
}
