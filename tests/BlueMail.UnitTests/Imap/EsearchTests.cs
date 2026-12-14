using BlueMail.Imap;
using BlueMail.MailStore;
using FluentAssertions;

namespace BlueMail.UnitTests.Imap;

/// <summary>ESEARCH responses (RFC 4731 3.1, with RFC 7162 3.1.5 MODSEQ).</summary>
public class EsearchTests
{
    private static ImapMessageRow Row(long uid, long modseq) =>
        new(uid, Guid.NewGuid(), modseq, false, false, false, false, false, false, [], DateTimeOffset.UnixEpoch, 100);

    // Messages 1..5 with UIDs 10, 11, 12, 20, 30 and modseqs 7, 3, 9, 4, 5; the search found messages 1, 2, 3 and 5.
    private static readonly List<(int Seq, ImapMessageRow Row)> Hits =
        [(1, Row(10, 7)), (2, Row(11, 3)), (3, Row(12, 9)), (5, Row(30, 5))];

    private static string Run(bool uid, string[] returns, bool modseq = false, List<(int Seq, ImapMessageRow Row)>? hits = null)
    {
        hits ??= Hits;
        var numbers = hits.Select(h => uid ? h.Row.Uid : h.Seq).ToList();
        return ImapSession.Esearch("A1", uid, returns.ToHashSet(), hits, numbers, modseq);
    }

    [Fact]
    public void Min_max_all_and_count_by_sequence_number_and_by_uid()
    {
        Run(false, ["MIN", "MAX", "ALL", "COUNT"]).Should().Be("* ESEARCH (TAG \"A1\") MIN 1 MAX 5 ALL 1:3,5 COUNT 4");
        Run(true, ["MIN", "MAX", "ALL", "COUNT"]).Should().Be("* ESEARCH (TAG \"A1\") UID MIN 10 MAX 30 ALL 10:12,30 COUNT 4");
        Run(true, ["COUNT"]).Should().Be("* ESEARCH (TAG \"A1\") UID COUNT 4");
    }

    [Fact]
    public void Esort_all_keeps_the_sort_order_and_joins_only_ascending_runs()
    {
        // RFC 5267 3.1: SORT RETURN (ALL) lists the messages in the sort order.
        List<(int Seq, ImapMessageRow Row)> sorted = [(5, Row(30, 5)), (1, Row(10, 7)), (2, Row(11, 3)), (3, Row(12, 9))];
        var numbers = sorted.Select(h => (long)h.Seq).ToList();
        ImapSession.Esearch("A1", false, new HashSet<string> { "MIN", "MAX", "ALL", "COUNT" }, sorted, numbers, false, ordered: true)
            .Should().Be("* ESEARCH (TAG \"A1\") MIN 1 MAX 5 ALL 5,1:3 COUNT 4");
    }

    [Theory]
    [InlineData("1:1", "1:1 1")]
    [InlineData("4:2", "2:4 2:3,5")]   // reversed range is normalised
    [InlineData("2:10", "2:10 2:3,5")]
    [InlineData("5:6", "5:6 NIL")]
    [InlineData("-1:-2", "-1:-2 3,5")] // counted from the end (RFC 9394)
    [InlineData("-3:-1", "-1:-3 2:3,5")]
    public void Partial_returns_the_messages_at_those_positions(string range, string expected)
    {
        var numbers = Hits.Select(h => (long)h.Seq).ToList();
        ImapSession.Esearch("A1", false, new HashSet<string>(), Hits, numbers, false, partial: ImapSession.Partial.Parse(range))
            .Should().Be($"* ESEARCH (TAG \"A1\") PARTIAL ({expected})");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1:*")]
    [InlineData("*:1")]
    [InlineData("0:3")]
    [InlineData("-1:3")]
    public void Bad_partial_ranges_are_rejected(string range) =>
        FluentActions.Invoking(() => ImapSession.Partial.Parse(range)).Should().Throw<ImapBadException>();

    [Fact]
    public void Nothing_found_gives_only_the_count()
    {
        Run(false, ["MIN", "MAX", "ALL"], hits: []).Should().Be("* ESEARCH (TAG \"A1\")");
        Run(true, ["MIN", "COUNT"], modseq: true, hits: []).Should().Be("* ESEARCH (TAG \"A1\") UID COUNT 0");
    }

    [Fact]
    public void Modseq_is_the_highest_of_the_messages_returned()
    {
        Run(false, ["ALL"], modseq: true).Should().EndWith(" MODSEQ 9");
        Run(false, ["MIN"], modseq: true).Should().Be("* ESEARCH (TAG \"A1\") MIN 1 MODSEQ 7");
        Run(false, ["MAX"], modseq: true).Should().Be("* ESEARCH (TAG \"A1\") MAX 5 MODSEQ 5");
        Run(false, ["MIN", "MAX"], modseq: true).Should().EndWith(" MODSEQ 7");
        Run(false, ["MIN"]).Should().NotContain("MODSEQ");
    }
}
