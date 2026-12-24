using System.Diagnostics;
using BlueMail.Scanner;

namespace BlueMail.UnitTests.Scanner;

public sealed class LzmaTests
{
    /// <summary>LZMA2 chunks of one byte each, every one with new coder properties.</summary>
    private static byte[] Chunks(int count, byte properties) =>
        [.. Enumerable.Repeat((byte[])[0xE0, 0, 0, 0, 5, properties, 0, 0, 0, 0, 0, 0], count).SelectMany(c => c), 0];

    [Fact]
    public void Chunks_with_new_properties_cost_no_more_than_their_size()
    {
        // BUG-598: lc=8 lp=4 took 6 MB of tables, made anew for every 12 bytes: a 7z file of 16 MB kept the scanner busy for an hour.
        // LZMA2 allows lc + lp up to 4 only (xz and 7-Zip refuse more).
        var watch = Stopwatch.StartNew();
        Lzma.DecodeLzma2(Chunks(5000, 8 + 9 * 4), 5000).Should().BeNull();
        Lzma.DecodeLzma2(Chunks(5000, 3 + 9 * 1), 5000).Should().HaveCount(5000, "lc=3 lp=1 is allowed");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(long.MaxValue - 40)]
    [InlineData(long.MaxValue)]
    [InlineData(1000)]
    public void A_directory_said_to_be_past_the_end_is_an_unreadable_archive(long offset)
    {
        // BUG-599: 32 + offset + size went past 2^63 and passed the check; the scan ended with an exception instead of an answer.
        var file = new byte[200];
        ((byte[])[(byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C, 0, 4]).CopyTo(file, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(12), offset);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(20), 20);
        ArchiveListing.SevenZip(new MemoryStream(file), out _).Should().BeFalse();
    }
}
