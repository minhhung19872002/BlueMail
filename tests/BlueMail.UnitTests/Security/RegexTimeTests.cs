using System.Diagnostics;
using System.Text;
using System.Net;
using BlueMail.Antispam;
using BlueMail.Application.Features.Antispam;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Mail;
using BlueMail.Dns;
using BlueMail.Scanner;

namespace BlueMail.UnitTests.Security;

/// <summary>
/// HTML from strangers is read with regular expressions in the MX spam filter, booking import, link preview and the
/// attachment scanner. A tag that never closes made each of them scan to the end of the text from every start: quadratic,
/// minutes for one 1 MB message (docs/08 BUG-151). They run without backtracking now: linear in the input.
/// The timings run alone (<see cref="TimingCollection"/>): beside the other test classes a 0.7 s case once took over 3 s.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class RegexTimeTests
{
    private const int Size = 1 << 20;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    private static string Repeat(string s) => new StringBuilder(Size + s.Length).Insert(0, s, (Size / s.Length) + 1).ToString();

    private static void Quick(Action run)
    {
        var watch = Stopwatch.StartNew();
        run();
        watch.Elapsed.Should().BeLessThan(Limit);
    }

    [Theory]
    [InlineData("<a ")]
    [InlineData("<a href=x>")]
    [InlineData("<")]
    public void Spam_link_facts_of_hostile_html_are_quick(string unit) => Quick(() => SpamInputs.HtmlFacts(Repeat(unit)));

    [Theory]
    [InlineData("a", " ", "b")]
    [InlineData("", "re:", "b")]
    [InlineData("", "[a] ", "b")]
    [InlineData("a[1]", " ", "b")]
    public void A_hostile_subject_is_normalised_quickly(string start, string unit, string end) =>
        Quick(() => BlueMail.MailStore.SubjectNormalizer.Normalize(start + Repeat(unit)[..(256 * 1024)] + end, out _));

    [Fact]
    public void Quoted_printable_with_long_runs_of_spaces_is_decoded_quickly()
    {
        var text = Encoding.ASCII.GetBytes(new string(' ', Size) + "a \r\nb");
        byte[] decoded = [];
        Quick(() => decoded = BlueMail.Mime.TransferDecoding.DecodeQuotedPrintable(text));
        Encoding.ASCII.GetString(decoded).Should().Be(new string(' ', Size) + "a\r\nb");
    }

    /// <summary>Encoded words that never end were each looked at to the end of the field; a message has many such fields (BUG-480).</summary>
    [Theory]
    [InlineData("=?a?B?x", "")]
    [InlineData("=?a?Q?x", " ?=")]
    [InlineData("=?a", "")]
    [InlineData("=?a?Q?x ", "?=")]
    public void Encoded_words_without_an_end_are_read_quickly(string unit, string end)
    {
        var field = Repeat(unit)[..(250 * 1024 / unit.Length * unit.Length)] + end;
        Quick(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                BlueMail.Mime.EncodedWords.Decode(field).Should().HaveLength(field.Length);
            }
        });
    }

    /// <summary>Many elements side by side, at the most the reading pane shows (BUG-481).</summary>
    [Theory]
    [InlineData("<p>")]
    [InlineData("<br>x")]
    [InlineData("</p>")]
    [InlineData("<b\n")]
    public void Very_many_elements_side_by_side_are_cleaned_quickly(string unit)
    {
        var html = Repeat(unit)[..(BlueMail.Application.Features.Mail.GetMessageBodyHandler.MaxHtmlChars / unit.Length * unit.Length)];
        BlueMail.Application.Features.Mail.MailHtml.Sanitize("<p>warm", _ => null, u => u, false);
        Quick(() => BlueMail.Application.Features.Mail.MailHtml.Sanitize(html, _ => null, u => u, false));
    }

    [Theory]
    [InlineData("<p>a &amp; b &lt; c\u00a0</p><pre>\n\nx</pre><pre>\nx</pre><br><hr><img src=\"cid:a\" alt='\"&'><ul><li>1<li>2</ul>")]
    [InlineData("<table><tr><td bgcolor=red>x<td>y</table><!-- c --><b><i>z</b></i> tail")]
    [InlineData("")]
    public void Cleaned_html_is_written_as_the_library_writes_it(string html)
    {
        var sanitizer = new Ganss.Xss.HtmlSanitizer();
        var body = sanitizer.SanitizeDom(html).Body!;
        BlueMail.Application.Features.Mail.MailHtml.Write(body, sanitizer.OutputFormatter).Should().Be(sanitizer.Sanitize(html));
    }

    /// <summary>A stranger's invitation of folded lines only (BUG-482).</summary>
    [Fact]
    public void An_invitation_folded_into_very_many_lines_is_read_quickly()
    {
        BlueMail.Mime.CalendarInvite? invite = null;
        Quick(() => invite = BlueMail.Mime.CalendarInvite.Parse("BEGIN:VEVENT\r\nUID:1\r\nSUMMARY:a\r\n" + Repeat(" b\r\n") + "END:VEVENT\r\n"));
        invite!.Summary.Should().StartWith("abbb");
    }

    [Fact]
    public void A_report_folded_into_very_many_lines_is_read_quickly()
    {
        var raw = Encoding.ASCII.GetBytes("Content-Type: multipart/report; boundary=b\r\n\r\n--b\r\nContent-Type: message/delivery-status\r\n\r\nReporting-MTA: dns; mx.test\r\n\r\n"
                                          + "Final-Recipient: rfc822; a@b.test\r\nAction: failed\r\nDiagnostic-Code: smtp; 550\r\n" + Repeat(" abc\r\n") + "\r\n--b--\r\n");
        var report = BlueMail.Application.Features.Sending.ParsedReport.None;
        Quick(() => report = BlueMail.Application.Features.Sending.ReportParser.Parse(raw));
        report.Recipients.Should().ContainSingle().Which.Diagnostic.Should().StartWith("smtp; 550 abc abc");
    }

    [Fact]
    public void Spam_tokens_of_a_text_cut_inside_an_emoji_are_read()
    {
        Tokenizer.Tokens(new string(' ', 199_990) + "hello    \U0001F600").Should().Equal("hello");
        Tokenizer.Tokens("a\uD800b hello").Should().Contain("hello");
    }

    [Theory]
    [InlineData("<script ")]
    [InlineData("<script type=\"application/ld+json\">")]
    public void Booking_markup_of_hostile_html_is_quick(string unit) => Quick(() => ReservationParser.Parse(Repeat(unit), TimeZoneInfo.Utc));

    [Theory]
    [InlineData("<title>")]
    [InlineData("<meta ")]
    public void Link_preview_of_a_hostile_page_is_quick(string unit) =>
        Quick(() => LinkPreviewParser.Parse(Repeat(unit), new Uri("https://tin.example.vn/")));

    [Theory]
    [InlineData("<")]
    [InlineData("<a")]
    public void A_hostile_list_unsubscribe_header_is_read_quickly(string unit)
    {
        // BUG-165: "<([^>]+)>" with a 1 s timeout threw on a long header without ">", so unsubscribing answered 500.
        Quick(() => UnsubscribeOptions.Parse(Repeat(unit), null).Any.Should().BeFalse());
    }

    [Fact]
    public void A_meta_tag_with_one_long_word_is_read_quickly() =>
        Quick(() => LinkPreviewParser.Parse("<meta " + new string('a', 256 * 1024) + ">", new Uri("https://tin.example.vn/")));

    [Fact]
    public void A_list_pattern_of_many_wildcards_is_matched_quickly()
    {
        // BUG-165: "*a*a*…" became ".*a.*a…": backtracking with a 200 ms timeout whose exception ended the session.
        var pattern = string.Concat(Enumerable.Repeat("*a", 40)) + "*b";
        Quick(() => BlueMail.Imap.ImapSession.Matches(pattern, new string('a', 200)).Should().BeFalse());
    }

    [Theory]
    [InlineData("<Relationship ")]
    [InlineData("instr")]
    public void Office_parts_that_never_close_a_tag_are_read_quickly(string unit)
    {
        // BUG-166: the attachment scanner reads up to 32 MB per part; these two backtracked over every start (1.4 s and 3.7 s per MB).
        var xml = string.Concat(Enumerable.Repeat(Repeat(unit), 4));
        Quick(() => OfficeOpenXml.AnalyzeRelationships("r.xml.rels", Encoding.UTF8.GetBytes(xml), out _).Should().BeEmpty());
        Quick(() => OfficeOpenXml.AnalyzeDocumentPart("document.xml", Encoding.UTF8.GetBytes(xml)).ToList().Should().BeEmpty());
    }

    [Fact]
    public void Html_with_many_base64_runs_just_short_of_the_limit_is_read_quickly()
    {
        // BUG-166: "[A-Za-z0-9+/]{4000,}" took about 0.3 s per MB of near-miss runs; one pass now.
        Quick(() => HtmlAnalyzer.HasLongBase64Run(string.Concat(Enumerable.Repeat(Repeat(new string('A', 3999) + "!"), 32))).Should().BeFalse());
        HtmlAnalyzer.HasLongBase64Run("x" + new string('A', 4000) + "=").Should().BeTrue();
        HtmlAnalyzer.HasLongBase64Run(new string('A', 3999) + "!" + new string('A', 3999)).Should().BeFalse();
    }

    [Fact]
    public void Html_nested_a_hundred_thousand_deep_is_shown_quickly_as_text()
    {
        // BUG-171: the sanitizer's parser is quadratic in nesting depth: 100 000 <div> (600 KB) took two minutes per opening.
        var html = string.Concat(Enumerable.Repeat("<div>", 100_000)) + "the text";
        Quick(() => MailHtml.Sanitize(html, _ => null, u => u, showRemote: false).Html.Should().Contain("the text").And.NotContain("<div><div>"));
        var normal = string.Concat(Enumerable.Repeat("<div>", 50)) + "<p>a<p>b<br><img src=\"https://x.example/a.png\"><table><tr><td>c<td>d</table>";
        MailHtml.Sanitize(normal, _ => null, u => u, showRemote: true).Html.Should().Contain("<div><div>", "ordinary nesting stays HTML");
        MailHtml.EstimatedDepth(string.Concat(Enumerable.Repeat("<!--[if mso]><p>x<br><!-- y -->", 5000)) + "<div></div>").Should().Be(1);
    }

    [Fact]
    public async Task Scanning_a_hostile_password_page_is_quick()
    {
        var scanner = BlueMailScanners.Create(new MalwareHashList(), new PatternRuleScanner());
        var page = Encoding.UTF8.GetBytes("<input type=\"password\">" + Repeat("<form "));
        var watch = Stopwatch.StartNew();
        await scanner.ScanAsync(new MemoryStream(page), "login.html");
        watch.Elapsed.Should().BeLessThan(Limit);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("a.")]
    public void A_hostile_sender_name_is_scored_quickly(string unit) => Quick(() => SpamRules.Score(new SpamInput
    {
        RemoteIp = IPAddress.Parse("203.0.113.10"), Spf = "pass", Dmarc = "pass", FromAddress = "an@partner.example", FromName = Repeat(unit),
        Date = DateTimeOffset.UtcNow, HasMessageId = true, OurDomains = ["bluemail.test"], OurHostname = "mx.bluemail.test",
    }, null));

    [Fact]
    public void A_hostile_style_attribute_is_sanitised_quickly() =>
        Quick(() => MailHtml.Sanitize("<p style=\"" + Repeat("url(") + "\">x</p>", _ => null, u => u, false));

    [Fact]
    public void A_display_name_naming_a_domain_is_still_found()
    {
        var input = new SpamInput
        {
            RemoteIp = IPAddress.Parse("203.0.113.10"), Spf = "pass", Dmarc = "pass", FromAddress = "an@partner.example",
            FromName = "Hỗ trợ support@bluemail.test", Date = DateTimeOffset.UtcNow, HasMessageId = true, OurDomains = ["bluemail.test"],
            OurHostname = "mx.bluemail.test",
        };
        SpamRules.Score(input, null).Hits.Should().Contain(h => h.Code.StartsWith("FROM_NAME", StringComparison.Ordinal));
    }

    [Fact]
    public void Links_are_still_read_as_before()
    {
        var (links, images) = SpamInputs.HtmlFacts("<p><A class=b HREF=\"https://x.example/a?b=1&amp;c=2\">Bấm <b>đây</b></a> <a name=top>x</a><a href='http://y.test'>y</a><img src=z></p>");
        links.Should().Equal(("https://x.example/a?b=1&c=2", "Bấm  đây"), ("http://y.test", "y"));
        images.Should().Be(1);
    }
}

/// <summary>Tests that measure time: run after the parallel ones, with no other test competing for the processor.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    public const string Name = "timing";
}
