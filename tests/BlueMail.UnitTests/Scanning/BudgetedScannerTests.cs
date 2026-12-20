using BlueMail.Application.Scanning;
using BlueMail.Scanner;

namespace BlueMail.UnitTests.Scanning;

public class BudgetedScannerTests
{
    /// <summary>Holds every scan until released, and counts the scans running at once.</summary>
    private sealed class Gate : IFileScanner
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Running;

        public async Task<ScanResult> ScanAsync(Stream content, string? fileName, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Running);
            try
            {
                if (fileName != "small.txt")
                {
                    await Release.Task.WaitAsync(ct);
                }

                return ScanResult.Clean("");
            }
            finally
            {
                Interlocked.Decrement(ref Running);
            }
        }
    }

    private static MemoryStream Zip(int length)
    {
        var bytes = new byte[length];
        bytes[0] = (byte)'P';
        bytes[1] = (byte)'K';
        return new MemoryStream(bytes);
    }

    [Fact]
    public async Task Scans_that_may_need_much_memory_wait_for_each_other_and_small_ones_pass()
    {
        // BUG-295: a 2.4 MB zip with a 30 MB HTML page took 88 MB at once in the scanner, outside every reservation.
        var gate = new Gate();
        using var scanner = new BudgetedScanner(gate);
        var first = scanner.ScanAsync(Zip(2 * 1024 * 1024), "a.zip");
        await Task.Delay(100);
        scanner.InUseMb.Should().Be(BudgetedScanner.DefaultBudgetMb, "a zip may expand to the whole budget");

        var second = scanner.ScanAsync(new OneWay(Zip(2 * 1024 * 1024)), "b.zip");
        (await scanner.ScanAsync(new MemoryStream(new byte[100_000]), "small.txt")).Status.Should().Be(ScanStatus.Clean);
        await Task.Delay(200);
        second.IsCompleted.Should().BeFalse();
        gate.Running.Should().Be(1, "the second large scan waits for the first");

        gate.Release.SetResult();
        (await first).Status.Should().Be(ScanStatus.Clean);
        (await second.WaitAsync(TimeSpan.FromSeconds(10))).Status.Should().Be(ScanStatus.Clean);
        scanner.InUseMb.Should().Be(0);
    }

    [Theory]
    [InlineData(10_000, "PK", 1_000_000)]
    [InlineData(10_000, "\u001f\u008b", 1_000_000)]
    [InlineData(10_000, "%P", 30_000)]
    public void A_scan_is_estimated_from_the_size_and_kind_of_the_file(long length, string head, long expected) =>
        BudgetedScanner.Estimate(length, head.Select(c => (byte)c).ToArray()).Should().Be(expected);

    /// <summary>A stream that can be read once, like an attachment's decoded body.</summary>
    private sealed class OneWay(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
