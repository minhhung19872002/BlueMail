using BlueMail.Imap;
using BlueMail.MailStore;
using BlueMail.Protocols.Imap;

namespace BlueMail.UnitTests.Imap;

/// <summary>BUG-324: VANISHED (EARLIER) from the removal history, or from the UIDs missing in the folder when the history is pruned.</summary>
public sealed class VanishedRangesTests
{
    private static List<ImapMessageRow> Rows(params long[] uids) =>
        [.. uids.Select(u => new ImapMessageRow(u, Guid.NewGuid(), 1, false, false, false, false, false, false, [], DateTimeOffset.UtcNow, 10))];

    private static ImapSequenceSet Set(string text) => ImapSequenceSet.TryParse(text, out var s) ? s : throw new FormatException(text);

    [Fact]
    public void The_history_gives_its_removed_uids_as_ranges()
    {
        var r = ImapSession.VanishedRanges([2, 3, 4, 7, 9], Rows(1, 5, 9), 10, null, 9);
        ImapSession.RangeSet(r).Should().Be("2:4,7", "9 is in the folder again");
        ImapSession.RangeSet(ImapSession.VanishedRanges([2, 3, 4, 7], Rows(1), 10, Set("3:7"), 9)).Should().Be("3:4,7");
    }

    [Fact]
    public void Without_history_every_uid_missing_below_uidnext_is_named()
    {
        ImapSession.RangeSet(ImapSession.VanishedRanges(null, Rows(3, 4, 8), 10, null, 10)).Should().Be("1:2,5:7,9:10");
        ImapSession.RangeSet(ImapSession.VanishedRanges(null, Rows(), 5, null, 5)).Should().Be("1:5");
        ImapSession.RangeSet(ImapSession.VanishedRanges(null, Rows(1, 2), 2, null, 2)).Should().BeEmpty();
    }

    [Fact]
    public void Without_history_only_the_clients_set_is_named()
    {
        ImapSession.RangeSet(ImapSession.VanishedRanges(null, Rows(3, 4, 8), 10, Set("2,6:*,1"), 10)).Should().Be("1:2,6:7,9:10");
        ImapSession.RangeSet(ImapSession.VanishedRanges(null, Rows(3, 4, 8), 10, Set("9:5,4:6"), 10)).Should().Be("5:7,9");
    }
}
