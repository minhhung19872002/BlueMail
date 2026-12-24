using BlueMail.Imap;
using BlueMail.MailStore;
using FluentAssertions;

namespace BlueMail.UnitTests.Imap;

/// <summary>SORT (RFC 5256, RFC 5957); expectations from Dovecot imaptest's sort-* scripts.</summary>
public class ImapSortTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData(" ", "")]
    [InlineData("a", "a")]
    [InlineData("[foo] Fwd: [bar] Re: fw: b (fWd)  (fwd)", "b")]
    [InlineData("b (a)", "b (a)")]
    [InlineData("Re: [FWD: c]", "c")]
    [InlineData("[xyz]", "[xyz]")]
    [InlineData("Re: b", "b")]
    [InlineData("RE: C", "C")]
    [InlineData("Ad: Re: Ad: Re: Ad: x", "Ad: Re: Ad: Re: Ad: x")]
    [InlineData("Re:   Re[2]:\tthe   plan", "the plan")]
    [InlineData("[list] subject", "subject")]
    [InlineData("Fw : x", "x")]
    public void Base_subject(string subject, string expected) => Check(subject, expected);

    [Theory]
    [InlineData("[]")]
    [InlineData("[a] ")]
    [InlineData("re:")]
    [InlineData("[a]re:")]
    [InlineData("(fwd)")]
    [InlineData("[fwd:")]
    public void A_subject_as_long_as_a_header_may_be_takes_no_time(string part)
    {
        // BUG-591: each part looked at all the ones after it again: one message kept SORT and THREAD busy for seconds.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        ImapSort.BaseSubject(string.Concat(Enumerable.Repeat(part, 256 * 1024 / part.Length)) + "x");
        ImapSort.BaseSubject("x" + string.Concat(Enumerable.Repeat(part, 256 * 1024 / part.Length)));
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    private static void Check(string subject, string expected) => ImapSort.BaseSubject(subject).Should().Be(expected);

    private static ImapSort.Item Msg(int seq, string subject = "", long size = 1, string? from = null, string? fromName = null, string? to = null,
        string? cc = null, DateTimeOffset? date = null, DateTimeOffset? arrival = null) =>
        new(seq, new ImapMessageRow(seq, Guid.NewGuid(), 1, false, false, false, false, false, false, [], arrival ?? DateTimeOffset.UnixEpoch, size),
            new ImapSortMeta(subject, from, fromName, to, null, cc, date));

    private static int[] Sort(IEnumerable<ImapSort.Item> items, params (string, bool)[] keys) =>
        [.. ImapSort.Order([.. items], keys).Select(i => i.Seq)];

    [Fact]
    public void Subjects_compare_with_ascii_casemap_and_ties_go_by_sequence()
    {
        // imaptest sort-subject (messages 1-14 as in sort-subject.mbox, without the undecodable 15th).
        string[] subjects = ["a", "C", "b", "_", "[foo] Fwd: [bar] Re: fw: b (fWd)  (fwd)", "b (a)", "Re: [FWD: c]", "[xyz]", "", " ", "Re: b", "RE: C",
            "Re: c", "Ad: Re: Ad: Re: Ad: x"];
        var items = subjects.Select((s, i) => Msg(i + 1, s, size: i + 1)).ToList();
        Sort(items, ("SUBJECT", false)).Should().Equal(9, 10, 1, 14, 3, 5, 11, 6, 2, 7, 12, 13, 8, 4);
        Sort(items, ("SUBJECT", true)).Should().Equal(4, 8, 2, 7, 12, 13, 6, 3, 5, 11, 14, 1, 9, 10);
        Sort(items, ("SUBJECT", false), ("SIZE", true)).Should().Equal(10, 9, 1, 14, 11, 5, 3, 6, 13, 12, 7, 2, 8, 4);
    }

    [Fact]
    public void Addresses_use_the_local_part_and_display_uses_the_name()
    {
        var items = new[]
        {
            Msg(1, from: "user2@domain2.org", to: "user2@domain2.org", cc: "user2@domain2.org"),
            Msg(2, from: "user2@domain1.org", to: "user2@domain1.org", cc: "user2@domain1.org"),
            Msg(3, from: "user1@domain1.org", to: "user1@domain1.org", cc: "user1@domain1.org"),
        };
        Sort(items, ("FROM", false)).Should().Equal(3, 1, 2);
        Sort(items, ("CC", true)).Should().Equal(1, 2, 3);
        Sort(items, ("TO", false), ("ARRIVAL", true)).Should().Equal(3, 1, 2);

        var display = new[]
        {
            Msg(1, from: "a@b.c", fromName: "foo bar"), Msg(2, from: "b@c.d"), Msg(3, from: "d"), Msg(4, from: "e@f.g", fromName: "foo aar"),
            Msg(5, from: "f@g.h", fromName: "foo car"),
        };
        Sort(display, ("DISPLAYFROM", false)).Should().Equal(2, 3, 4, 1, 5);
        Sort(display, ("DISPLAYFROM", true)).Should().Equal(5, 1, 4, 3, 2);
    }

    [Theory]
    [InlineData("a: xx@xx.org, yy@yy.org;", "a")]
    [InlineData("empty:;", "empty")]
    [InlineData("\"The Team\" (x): a@b.c;", "The Team")]
    [InlineData("=?iso-8859-1?q?Gr=FCn?=: a@b.c;", "Gr\u00fcn")]
    [InlineData("foo bar <a@b.c>, g: x@y.z;", null)]
    [InlineData("a@b.c", null)]
    [InlineData("d", null)]
    [InlineData("", null)]
    public void The_first_group_name_is_found(string header, string? expected) =>
        BlueMail.Mime.AddressParser.FirstGroupName(header).Should().Be(expected);

    [Fact]
    public void A_group_first_sorts_by_its_name()
    {
        // imaptest sort-display-to and sort-addresses (Cc "user2: blah@domain1.org;").
        ImapSort.Item To(int seq, string? addr, string? name = null, string? group = null) =>
            new(seq, new ImapMessageRow(seq, Guid.NewGuid(), 1, false, false, false, false, false, false, [], DateTimeOffset.UnixEpoch, 1),
                new ImapSortMeta("", null, null, addr, name, addr, null, group, group));
        var items = new[]
        {
            To(1, "a@b.c", "foo bar"), To(2, "b@c.d"), To(3, "d"), To(4, "e@f.g", "foo aar"), To(5, "f@g.h", "foo car"),
            To(6, "xx@xx.org", group: "a"), To(7, "aa@aa.org", group: "z"), To(8, null, group: "empty"),
        };
        Sort(items, ("DISPLAYTO", false)).Should().Equal(6, 2, 3, 8, 4, 1, 5, 7);
        Sort(items, ("DISPLAYTO", true)).Should().Equal(7, 5, 1, 4, 8, 3, 2, 6);

        var cc = new[] { To(1, "user2@domain2.org"), To(2, "blah@domain1.org", group: "user2"), To(3, "user1@domain1.org") };
        Sort(cc, ("CC", false)).Should().Equal(3, 1, 2);
        Sort(cc, ("TO", true)).Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Date_falls_back_to_the_arrival_time()
    {
        var p2 = TimeSpan.FromHours(2);
        DateTimeOffset At(int h, int m = 0, int s = 0) => new(2008, 2, 22, h, m, s, p2);
        var items = new[]
        {
            Msg(1, date: At(0), arrival: At(23), size: 1), Msg(2, date: At(2), arrival: At(22), size: 2), Msg(3, date: At(1), arrival: At(21), size: 3),
            Msg(4, date: At(2), arrival: At(20), size: 4), Msg(5, arrival: At(1, 30, 23), size: 5), Msg(6, date: At(2), arrival: At(18), size: 6),
            Msg(7, arrival: At(1), size: 7),
        };
        Sort(items, ("DATE", false)).Should().Equal(1, 3, 7, 5, 2, 4, 6);
        Sort(items, ("DATE", true)).Should().Equal(2, 4, 6, 5, 3, 7, 1);
        Sort(items, ("DATE", false), ("SIZE", true)).Should().Equal(1, 7, 3, 5, 6, 4, 2);
    }
}
