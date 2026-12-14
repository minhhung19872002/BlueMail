using System.Diagnostics;
using System.Text;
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
/// </summary>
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
    [InlineData("<script ")]
    [InlineData("<script type=\"application/ld+json\">")]
    public void Booking_markup_of_hostile_html_is_quick(string unit) => Quick(() => ReservationParser.Parse(Repeat(unit), TimeZoneInfo.Utc));

    [Theory]
    [InlineData("<title>")]
    [InlineData("<meta ")]
    public void Link_preview_of_a_hostile_page_is_quick(string unit) =>
        Quick(() => LinkPreviewParser.Parse(Repeat(unit), new Uri("https://tin.example.vn/")));

    [Fact]
    public async Task Scanning_a_hostile_password_page_is_quick()
    {
        var scanner = BlueMailScanners.Create(new MalwareHashList(), new PatternRuleScanner());
        var page = Encoding.UTF8.GetBytes("<input type=\"password\">" + Repeat("<form "));
        var watch = Stopwatch.StartNew();
        await scanner.ScanAsync(new MemoryStream(page), "login.html");
        watch.Elapsed.Should().BeLessThan(Limit);
    }

    [Fact]
    public void Links_are_still_read_as_before()
    {
        var (links, images) = SpamInputs.HtmlFacts("<p><A class=b HREF=\"https://x.example/a?b=1&amp;c=2\">Bấm <b>đây</b></a> <a name=top>x</a><a href='http://y.test'>y</a><img src=z></p>");
        links.Should().Equal(("https://x.example/a?b=1&c=2", "Bấm  đây"), ("http://y.test", "y"));
        images.Should().Be(1);
    }
}
