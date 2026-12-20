using System.IO.Compression;
using BlueMail.Scanner;

namespace BlueMail.UnitTests.Scanner;

/// <summary>Memory: with no other test running at the same time.</summary>
[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)]
public class NestedArchiveMemoryTests
{
    private static byte[] Zip(string name, byte[] data, CompressionLevel level)
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var s = z.CreateEntry(name, level).Open();
            s.Write(data);
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task Members_of_nested_archives_are_not_held_in_memory()
    {
        // BUG-294: a zip of stored zips (1.8 MB, ratio 16:1, under the bomb limit) made the scanner hold 240 MB at once.
        var rng = new Random(7);
        var c = new byte[30 * 1024 * 1024];
        for (var i = 0; i < c.Length; i += 40)
        {
            c[i + rng.Next(40)] = (byte)rng.Next(256);
        }

        var b = Zip("c.bin", c, CompressionLevel.NoCompression);
        var a = Zip("b.zip", b, CompressionLevel.NoCompression);
        var outer = Zip("a.zip", a, CompressionLevel.SmallestSize);
        (a.Length / outer.Length).Should().BeLessThan(ScannerPolicy.Default.MaxCompressionRatio, "not a bomb by its ratio");
        c = b = a = null;
        GC.Collect();
        long peak = 0;
        var done = false;
        var sampler = Task.Run(() => { while (!Volatile.Read(ref done)) { peak = Math.Max(peak, GC.GetTotalMemory(false)); Thread.Sleep(1); } });
        var baseLive = GC.GetTotalMemory(true);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var r = await new BlueMailScanner().ScanAsync(new MemoryStream(outer), "x.zip");
        Volatile.Write(ref done, true);
        await sampler;
        r.Status.Should().Be(ScanStatus.Clean);
        (peak - baseLive).Should().BeLessThan(48L * 1024 * 1024);
        (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(48L * 1024 * 1024);
    }
}
