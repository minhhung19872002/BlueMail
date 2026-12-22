using BlueMail.Application.Features.Mail;
using BlueMail.Imap;
using BlueMail.Mime;

namespace BlueMail.UnitTests.Security;

/// <summary>
/// Text of strangers must not decide how deep a method calls itself: a full stack cannot be caught in .NET, it ends the whole
/// process and with it every other session. A failure here ends the test process.
/// </summary>
public class DeepNestingTests
{
    [Fact]
    public void Groups_inside_groups_are_read_without_nesting_calls()
    {
        var text = string.Concat(Enumerable.Repeat("a:", 200_000)) + "x@a.test, y@a.test;, z@a.test";
        AddressParser.Parse(text).Select(a => a.Address).Should().Equal("x@a.test", "y@a.test", "z@a.test");
        AddressParser.Parse(string.Concat(Enumerable.Repeat("a:;", 50_000)) + "x@a.test").Should().ContainSingle();
    }

    [Fact]
    public void A_thread_as_long_as_the_references_make_it_is_written()
    {
        // 1000 messages, each naming 100 ids that go on from the last id of the one before: one line of 100 000 parents.
        var messages = Enumerable.Range(0, 1000).Select(m => new ImapThread.Message(m + 1, m + 1, "m" + m, null,
            [.. Enumerable.Range(m * 99, 100).Select(r => "r" + r)], "s" + m, DateTimeOffset.UnixEpoch.AddMinutes(m))).ToList();
        ImapThread.References(messages).Should().StartWith("(").And.Contain("1000");

        // Each message answers the one before: nothing to prune, sorted and written at full depth.
        var chain = Enumerable.Range(0, 50_000).Select(m => new ImapThread.Message(m + 1, m + 1, "m" + m, m == 0 ? null : "m" + (m - 1), [], "s",
            DateTimeOffset.UnixEpoch.AddMinutes(m))).ToList();
        ImapThread.References(chain).Should().Be("(" + string.Join(' ', Enumerable.Range(1, 50_000)) + ")");
    }

    [Theory]
    [InlineData("<p style=\"width:calc({0}1px{1})\">x</p>", "(", ")")]
    [InlineData("<p style=\"color:{0}red{1}\">x</p>", "var(--a,", ")")]
    [InlineData("<style>{0}p{{color:red}}{1}</style><p>x</p>", "@media all{", "}")]
    [InlineData("<style>{0}p{1}{{color:red}}</style><p>x</p>", ":not(", ")")]
    [InlineData("<style>p{{{0}{1}}}</style><p>x</p>", "a{", "}")]
    public void Styles_nested_deeply_do_not_end_the_process(string html, string open, string close)
    {
        var deep = string.Format(System.Globalization.CultureInfo.InvariantCulture, html, string.Concat(Enumerable.Repeat(open, 50_000)),
            string.Concat(Enumerable.Repeat(close, 50_000)));
        MailHtml.Sanitize(deep, _ => null, u => u, false).Html.Should().Contain("x");
    }
}
