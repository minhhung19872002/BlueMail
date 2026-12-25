using System.Text;
using BlueMail.Application.Features.Rules;
using BlueMail.Domain.Mail;
using BlueMail.MailStore;
using BlueMail.MailStore.Search;
using BlueMail.Mime;

namespace BlueMail.UnitTests.Rules;

public class SrsTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Forward_and_reverse_round_trip_case_insensitively()
    {
        var now = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);
        var srs = new Srs(Key, () => now);
        var a = srs.Forward("An.Nguyen@Doitac.test", "bluemail.test");
        a.Should().StartWith("SRS0=").And.EndWith("=doitac.test=An.Nguyen@bluemail.test");
        srs.Reverse(a).Should().Be("An.Nguyen@doitac.test");
        srs.Reverse(a.ToUpperInvariant()[..a.LastIndexOf('@')] + "@bluemail.test").Should().NotBeNull("MTAs may change the case of the local part");
        srs.Forward("", "bluemail.test").Should().BeEmpty("a bounce stays a bounce");
    }

    [Fact]
    public void Forged_or_old_addresses_are_refused()
    {
        var now = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);
        var a = new Srs(Key, () => now).Forward("x@doitac.test", "bluemail.test");
        new Srs(Key, () => now.AddDays(Srs.MaxAgeDays)).Reverse(a).Should().NotBeNull();
        new Srs(Key, () => now.AddDays(Srs.MaxAgeDays + 1)).Reverse(a).Should().BeNull("too old");
        new Srs(Key.Reverse().ToArray(), () => now).Reverse(a).Should().BeNull("another server's key");
        new Srs(Key, () => now).Reverse(a.Replace("=x@", "=y@", StringComparison.Ordinal)).Should().BeNull("changed address, same hash");
        new Srs(Key, () => now).Reverse("SRS0=abcd=aa=doitac.test@bluemail.test").Should().BeNull("malformed");
        new Srs(Key, () => now).Reverse("lan@bluemail.test").Should().BeNull();
    }

    [Fact]
    public void The_hash_cannot_be_guessed_through_rcpt_probes()
    {
        // MX answers every RCPT, so a short hash can be found by trying: 4 base32 characters were 2^20 tries for an address
        // that relays bounces to anyone for 21 days (BUG-212). 8 characters are 2^40.
        var now = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);
        var srs = new Srs(Key, () => now);
        srs.Forward("x@doitac.test", "bluemail.test").Should().MatchRegex("^SRS0=[a-z2-7]{8}=[a-z2-7]{2}=doitac\\.test=x@bluemail\\.test$");
        var a = srs.Forward("x@doitac.test", "bluemail.test");
        srs.Reverse("SRS0=" + a[5..9] + a[13..]).Should().BeNull("a shortened hash is not accepted");
    }

    [Fact]
    public void A_second_forwarder_writes_srs1_that_bounces_to_the_first_forwarder_and_does_not_grow()
    {
        var now = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);
        var first = new Srs(Key.Reverse().ToArray(), () => now); // doitac.test's forwarder, another key
        var ours = new Srs(Key, () => now);
        var hop1 = first.Forward("an@khach.test", "doitac.test");

        var srs1 = ours.Forward(hop1, "bluemail.test");
        srs1.Should().MatchRegex("^SRS1=[a-z2-7]{8}=doitac\\.test==[a-z2-7]{8}=[a-z2-7]{2}=khach\\.test=an@bluemail\\.test$");
        ours.Reverse(srs1).Should().Be(hop1, "the bounce goes to the first forwarder, which alone can check its hash");
        ours.Reverse(srs1.ToUpperInvariant()[..srs1.LastIndexOf('@')] + "@bluemail.test").Should().Be("SRS0" + hop1[4..hop1.LastIndexOf('@')].ToUpperInvariant() + "@doitac.test");
        first.Reverse(ours.Reverse(srs1)!).Should().Be("an@khach.test");

        // A third forwarder keeps the first one and only signs again: the address stays the same length.
        var third = new Srs(Enumerable.Repeat((byte)7, 32).ToArray(), () => now.AddDays(40));
        var again = third.Forward(srs1.Replace("@bluemail.test", "@relay.test", StringComparison.Ordinal), "chuyentiep.test");
        again.Length.Should().Be(srs1.Length - "bluemail.test".Length + "chuyentiep.test".Length);
        third.Reverse(again).Should().Be(hop1, "SRS1 carries no time: the first forwarder checks the age");

        ours.Reverse(srs1.Replace("=an@", "=em@", StringComparison.Ordinal)).Should().BeNull("changed opaque part, same hash");
        ours.Reverse(srs1.Replace("=doitac.test=", "=evil.test=", StringComparison.Ordinal)).Should().BeNull("changed first hop, same hash");
        ours.Reverse("SRS1=abcd=doitac.test@bluemail.test").Should().BeNull("malformed");
        Srs.IsSrs(srs1).Should().BeTrue();
    }
}

public class GmailFilterXmlTests
{
    private const string Sample = """
        <?xml version='1.0' encoding='UTF-8'?><feed xmlns='http://www.w3.org/2005/Atom' xmlns:apps='http://schemas.google.com/apps/2006'>
        <title>Mail Filters</title><id>tag:mail.google.com,2008:filters:1</id><updated>2026-11-20T10:00:00Z</updated>
        <author><name>Lan</name><email>lan@gmail.com</email></author>
        <entry><category term='filter'></category><title>Mail Filter</title><id>tag:mail.google.com,2008:filter:1</id><updated>2026-11-20T10:00:00Z</updated><content></content>
          <apps:property name='from' value='hoadon@evn.com.vn OR billing@vnpt.vn'/><apps:property name='label' value='Hoá đơn'/>
          <apps:property name='shouldArchive' value='true'/><apps:property name='shouldMarkAsRead' value='true'/><apps:property name='sizeOperator' value='s_sl'/>
          <apps:property name='size' value='1'/><apps:property name='sizeUnit' value='s_smb'/></entry>
        <entry><category term='filter'></category><title>Mail Filter</title><id>x</id><updated>2026-11-20T10:00:00Z</updated><content></content>
          <apps:property name='subject' value='"bao gia"'/><apps:property name='doesNotHaveTheWord' value='nhap'/><apps:property name='shouldNeverSpam' value='true'/>
          <apps:property name='smartLabelToApply' value='^smartlabel_promo'/><apps:property name='shouldAlwaysMarkAsImportant' value='true'/></entry>
        <entry><category term='filter'></category><title>Mail Filter</title><id>y</id><updated>2026-11-20T10:00:00Z</updated><content></content>
          <apps:property name='hasTheWord' value='x'/></entry>
        <entry><category term='filter'></category><title>Mail Filter</title><id>z</id><updated>2026-11-20T10:00:00Z</updated><content></content>
          <apps:property name='shouldStar' value='true'/><apps:property name='futureThing' value='1'/></entry>
        </feed>
        """;

    private static (IReadOnlyList<PortableFilter> Filters, IReadOnlyList<(int Entry, string Code, string? Detail)> Problems) Load(string xml) =>
        GmailFilters.Import(new MemoryStream(Encoding.UTF8.GetBytes(xml)));

    [Fact]
    public void An_entry_with_a_condition_we_do_not_know_is_not_imported_wider_than_it_was()
    {
        // BUG-588: the condition was left out and the filter made: "from x and <something new>, delete" deleted everything from x.
        string Entry(string more) => "<feed xmlns='http://www.w3.org/2005/Atom' xmlns:apps='http://schemas.google.com/apps/2006'><entry>"
            + $"<apps:property name='from' value='a@x.test'/><apps:property name='shouldTrash' value='true'/>{more}</entry></feed>";
        var (filters, problems) = Load(Entry("<apps:property name='olderThanDays' value='30'/>"));
        filters.Should().BeEmpty();
        problems.Should().ContainSingle().Which.Should().Be((1, "unknown_condition", "olderThanDays"));

        // An action we do not know leaves the filter what it matches.
        (filters, problems) = Load(Entry("<apps:property name='shouldArchiveLater' value='true'/><apps:property name='hasAttachment' value='false'/>"));
        filters.Should().ContainSingle().Which.Criteria.Should().Be("from:(a@x.test)");
        problems.Should().ContainSingle().Which.Code.Should().Be("unknown_property");
    }

    [Fact]
    public void A_control_character_in_one_filter_does_not_stop_the_export()
    {
        var xml = GmailFilters.Export([new PortableFilter("from:a\u0001b", new FilterActions { Star = true }, [])], "L\u0002an", "lan@x.test", DateTimeOffset.UnixEpoch);
        Load(xml).Filters.Should().ContainSingle().Which.Criteria.Should().Be("(from:ab)");
    }

    [Fact]
    public void Gmail_export_becomes_queries_our_parser_accepts()
    {
        var (filters, problems) = Load(Sample);
        filters.Should().HaveCount(2);
        filters[0].Criteria.Should().Be("from:(hoadon@evn.com.vn OR billing@vnpt.vn) larger:1M");
        filters[0].LabelNames.Should().Equal("Hoá đơn");
        filters[0].Actions.Should().Match<FilterActions>(a => a.SkipInbox && a.MarkRead);
        filters[1].Criteria.Should().Be("subject:(\"bao gia\") -(nhap)");
        filters[1].Actions.Should().Match<FilterActions>(a => a.NeverSpam && a.Category == "PROMOTIONS" && a.Important == "ALWAYS");
        problems.Select(p => (p.Entry, p.Code)).Should().Equal((3, "no_action"), (4, "unknown_condition"));
        foreach (var f in filters)
        {
            SearchParser.Parse(f.Criteria, SearchContext.Utc()).Should().NotBeNull(f.Criteria);
        }
    }

    [Fact]
    public void Export_then_import_keeps_query_labels_and_actions()
    {
        var original = new PortableFilter("from:(an OR binh) has:attachment -is:read",
            new FilterActions { SkipInbox = true, Star = true, Important = "NEVER", Category = "UPDATES", ForwardTo = "x@doitac.test", Trash = false }, ["Dự án/Q4"]);
        var xml = GmailFilters.Export([original], "Lan", "lan@bluemail.test", DateTimeOffset.UtcNow);
        xml.Should().StartWith("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        var (back, problems) = Load(xml);
        problems.Should().BeEmpty();
        back.Should().ContainSingle();
        back[0].Criteria.Should().Be("(from:(an OR binh) has:attachment -is:read)");
        back[0].LabelNames.Should().Equal("Dự án/Q4");
        back[0].Actions.Should().BeEquivalentTo(original.Actions);
    }

    [Fact]
    public void Export_then_import_keeps_a_filter_switched_off_and_the_one_that_stops_the_others()
    {
        // BUG-692: a filter switched off came back on, and "stop processing more rules" was lost.
        var xml = GmailFilters.Export([new PortableFilter("from:a", new FilterActions { Trash = true }, []) { Enabled = false },
            new PortableFilter("from:b", new FilterActions { StopProcessing = true }, [])], "Lan", "lan@bluemail.test", DateTimeOffset.UtcNow);
        var (back, problems) = Load(xml);
        problems.Should().BeEmpty();
        back.Select(f => (f.Enabled, f.Actions.Trash, f.Actions.StopProcessing, f.Entry)).Should().Equal((false, true, false, 1), (true, false, true, 2));
    }

    [Fact]
    public void Doctype_and_entities_are_refused()
    {
        var evil = "<?xml version='1.0'?><!DOCTYPE feed [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><feed xmlns='http://www.w3.org/2005/Atom'>&x;</feed>";
        var act = () => Load(evil);
        act.Should().Throw<System.Xml.XmlException>();
        var notGmail = () => Load("<rss/>");
        notGmail.Should().Throw<FormatException>();
    }
}

public class VacationRuleTests
{
    private static MessageFacts Facts(string raw)
    {
        var s = new MemoryStream(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")));
        return MessageFacts.Extract(MimeMessage.Parse(s), s);
    }

    private static readonly string[] Me = ["lan@bluemail.test"];

    [Theory]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\nSubject: hi\n\nx\n", "a@doitac.test", true)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\nSubject: hi\n\nx\n", null, false)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\nAuto-Submitted: auto-replied\n\nx\n", "a@doitac.test", false)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\nAuto-Submitted: no\n\nx\n", "a@doitac.test", true)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\nPrecedence: bulk\n\nx\n", "a@doitac.test", false)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\nList-Id: <news.doitac.test>\n\nx\n", "a@doitac.test", false)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\n\nx\n", "MAILER-DAEMON@doitac.test", false)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\n\nx\n", "owner-list@doitac.test", false)]
    [InlineData("From: a@doitac.test\nTo: lan@bluemail.test\n\nx\n", "list-request@doitac.test", false)]
    [InlineData("From: a@doitac.test\nTo: everyone@doitac.test\n\nx\n", "a@doitac.test", false)]
    [InlineData("From: lan@bluemail.test\nTo: lan@bluemail.test\n\nx\n", "lan@bluemail.test", false)]
    public void Rfc3834_conditions(string raw, string? envelopeFrom, bool expected) =>
        MailboxRules.MayAutoReply(Facts(raw), envelopeFrom, Me, ["lan@bluemail.test"]).Should().Be(expected);

    [Fact]
    public void Headers_are_counted_in_the_header_block_only()
    {
        var raw = Encoding.ASCII.GetBytes("Received: a\r\nreceived: b\r\nX-BlueMail-Loop: abc\r\nSubject: s\r\n\r\nReceived: not a header\r\n");
        MailboxRules.CountHeader(raw, "Received").Should().Be(2);
        MailboxRules.HeaderContains(raw, "X-BlueMail-Loop", "abc").Should().BeTrue();
        MailboxRules.HeaderContains(raw, "X-BlueMail-Loop", "zzz").Should().BeFalse();
    }

    [Fact]
    public void Filter_actions_map_to_store_changes()
    {
        var change = FilterJobWorker.ChangeOf(new FilterActions { SkipInbox = true, MarkRead = true, Category = "SOCIAL", LabelIds = [Guid.Empty] });
        change.Should().HaveCount(2);
        change[0].RemoveSystem.Should().Contain([SystemLabels.Inbox, SystemLabels.CategoryPrimary]).And.NotContain(SystemLabels.CategorySocial);
        change[0].AddSystem.Should().Equal(SystemLabels.CategorySocial);
        change[0].Seen.Should().BeTrue();
        change[1].AddLabels.Should().ContainSingle();
        FilterJobWorker.ChangeOf(new FilterActions { Trash = true })[0].AddSystem.Should().Equal(SystemLabels.Trash);
    }
}

public class MailLoopTests
{
    private static MimeMessage WithHops(int hops) => MimeMessage.Parse(new MemoryStream(Encoding.ASCII.GetBytes(
        string.Concat(Enumerable.Range(0, hops).Select(i => $"Received: from relay{i}.test by mx.bluemail.test; Mon, 23 Nov 2026 10:00:00 +0000\r\n"))
        + "From: a@x.test\r\nTo: g@bluemail.test\r\nSubject: s\r\n\r\nbody\r\n")));

    [Fact]
    public void A_message_that_went_round_too_many_hops_is_a_loop()
    {
        // Two organisations' groups with each other as outside members pass a message round for ever (BUG-252); RFC 5321 6.3.
        MailboxRules.TooManyHops(WithHops(MailboxRules.MaxHops)).Should().BeFalse();
        MailboxRules.TooManyHops(WithHops(MailboxRules.MaxHops + 1)).Should().BeTrue();
        MailboxRules.TooManyHops(WithHops(0)).Should().BeFalse();
    }
}
