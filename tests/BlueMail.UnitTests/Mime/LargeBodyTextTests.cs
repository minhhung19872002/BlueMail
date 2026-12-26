using System.Text;
using BlueMail.MailStore;
using BlueMail.Mime;

namespace BlueMail.UnitTests.Mime;

/// <summary>Only the beginning of a long body is read for its text (BUG-293).</summary>
public class LargeBodyTextTests
{
    [Fact]
    public void A_bounded_read_keeps_the_beginning_of_an_encoded_body()
    {
        var text = string.Concat(Enumerable.Repeat("Tiếng Việt có dấu ", 2000));
        var raw = Encoding.UTF8.GetBytes("Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"
                                         + Convert.ToBase64String(Encoding.UTF8.GetBytes(text), Base64FormattingOptions.InsertLineBreaks) + "\r\n");
        var m = MimeMessage.Parse(raw);
        m.Root.ReadText(new MemoryStream(raw)).Should().Be(text, "unbounded, as before");
        var start = m.Root.ReadText(new MemoryStream(raw), 1000);
        text.Should().StartWith(start.TrimEnd('\uFFFD'), "a character cut at the end is the only difference");
        Encoding.UTF8.GetByteCount(start).Should().BeLessThanOrEqualTo(1003);
    }

    [Theory]
    [InlineData("")]
    [InlineData("; charset=us-ascii")]
    [InlineData("; charset=iso-8859-1")]
    public void A_bounded_read_that_cuts_a_character_still_recognises_utf8_under_a_wrong_label(string charset)
    {
        var text = string.Concat(Enumerable.Repeat("Tiếng Việt có dấu 🙂 ", 2000));
        var raw = Encoding.UTF8.GetBytes($"Content-Type: text/plain{charset}\r\nContent-Transfer-Encoding: 8bit\r\n\r\n{text}");
        var m = MimeMessage.Parse(raw);
        for (var max = 1000; max < 1040; max++)
        {
            var start = m.Root.ReadText(new MemoryStream(raw), max);
            text.Should().StartWith(start, "the whole beginning was read as windows-1252 when the limit fell inside a character");
            Encoding.UTF8.GetByteCount(start).Should().BeInRange(max - 3, max);
        }
    }
}

/// <summary>Allocations: with no other test running at the same time.</summary>
[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)]
public class LargeBodyTextMemoryTests
{
    [Fact]
    public void The_facts_of_a_message_with_a_huge_html_body_are_taken_from_its_beginning()
    {
        // A stranger's 40 MB of HTML was decoded and converted whole: about 435 MB allocated, 320 MB at once, in the MX (384 MiB).
        var html = "<p>start</p>" + string.Concat(Enumerable.Repeat("<div class=\"c\"><p>row <b>bold</b> <a href=\"https://example.com/x\">link</a></p></div>\r\n", 480_000));
        var raw = Encoding.UTF8.GetBytes("From: a@doitac.test\r\nTo: b@bluemail.test\r\nSubject: x\r\nMIME-Version: 1.0\r\nContent-Type: text/html; charset=utf-8\r\n\r\n" + html);
        html = null;
        var parsed = MimeMessage.Parse(raw);
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var facts = MessageFacts.Extract(parsed, new MemoryStream(raw));
        (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(100L * 1024 * 1024);
        facts.BodyText.Should().StartWith("start");
        facts.BodyText.Length.Should().BeGreaterThan(SearchText.MaxBodyChars, "still more than what is indexed");
    }
}
