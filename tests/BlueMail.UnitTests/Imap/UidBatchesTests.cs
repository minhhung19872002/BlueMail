using BlueMail.Imap;
using FluentAssertions;

namespace BlueMail.UnitTests.Imap;

/// <summary>UIDBATCHES (draft-ietf-mailmaint-imap-uidbatches): ranges of batch-size messages, highest UIDs first.</summary>
public class UidBatchesTests
{
    private static readonly long[] Uids = [3, 4, 7, 8, 9, 15, 20];

    [Theory]
    [InlineData(1000, 1, int.MaxValue, " 20:3")]
    [InlineData(3, 1, int.MaxValue, " 20:9,8:4,3")]
    [InlineData(3, 2, 2, " 8:4")]
    [InlineData(2, 4, 9, " 3")]
    [InlineData(2, 5, 5, "")]
    public void Batches_count_messages_from_the_newest(int size, int first, int last, string expected) =>
        ImapSession.UidBatchLine("A1", Uids, size, first, last).Should().Be("* UIDBATCHES (TAG \"A1\")" + expected);

    [Fact]
    public void Empty_folder_has_no_ranges() =>
        ImapSession.UidBatchLine("A1", [], 500, 1, int.MaxValue).Should().Be("* UIDBATCHES (TAG \"A1\")");
}
