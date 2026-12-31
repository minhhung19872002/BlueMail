using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BlueMail.Scanner;

namespace BlueMail.UnitTests.Scanner;

/// <summary>Archives whose directory shows one name first while the file is written under another (BUG-435), and cut headers (BUG-434).</summary>
public class HiddenNameTests
{
    private static async Task<ScanResult> Scan(byte[] data, string name) => await new BlueMailScanner().ScanAsync(new MemoryStream(data), name);

    [Theory] // Outlook's default list has the first three and not .rdp (docs/00 D56)
    [InlineData("Shared.library-ms", ScanStatus.Malicious)]
    [InlineData("Results.search-ms", ScanStatus.Malicious)]
    [InlineData("Setup.appref-ms", ScanStatus.Malicious)]
    [InlineData("server.rdp", ScanStatus.Clean)]
    public async Task Windows_shortcut_files_are_blocked_as_in_Outlook(string name, ScanStatus expected) =>
        (await Scan("full address:s:server"u8.ToArray(), name)).Status.Should().Be(expected);

    private static byte[] Rar4(ushort flags, byte[] name, int headerRest)
    {
        var rest = new byte[Math.Max(headerRest, 25 + name.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(rest.AsSpan(19), (ushort)name.Length);
        name.CopyTo(rest, 25);
        byte[] head = [0, 0, 0x74, (byte)flags, (byte)(flags >> 8), (byte)(rest.Length + 7), (byte)((rest.Length + 7) >> 8)];
        return [.. "Rar!\x1A\x07\x00"u8, .. head, .. rest];
    }

    [Theory]
    [InlineData(25)]
    [InlineData(30)]
    [InlineData(32)]
    public async Task A_rar4_header_that_ends_before_its_high_sizes_is_no_error(int rest) =>
        (await Scan(Rar4(0x8100, [], rest), "a.rar")).DetectedType.Should().Be("rar");

    [Fact]
    public async Task The_unicode_name_of_a_rar4_member_counts()
    {
        // Plain "note.txt"; packed: high byte 0, "copy 5 characters" (n o t e .), then e x e given one by one.
        byte[] name = [.. "note.txt"u8, 0, 0x00, 0b11_00_00_00, 0x03, (byte)'e', (byte)'x', (byte)'e'];
        (await Scan(Rar4(0x8200, name, 0), "a.rar")).Status.Should().Be(ScanStatus.Malicious);

        // Only an accent differs: nothing to say.
        byte[] accent = [.. "note.txt"u8, 0, 0x1E, 0b01_11_00_00, 0xBF, 0x05];
        (await Scan(Rar4(0x8200, accent, 0), "a.rar")).Status.Should().Be(ScanStatus.Clean);
    }

    private static byte[] TarHeader(string name, char type, long size, bool ustar = true)
    {
        var h = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(h, 0);
        Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0')).CopyTo(h, 124);
        h[156] = (byte)type;
        if (ustar)
        {
            "ustar\0"u8.CopyTo(h.AsSpan(257));
        }

        h.AsSpan(148, 8).Fill((byte)' ');
        Encoding.ASCII.GetBytes(Convert.ToString(h.Sum(b => b), 8).PadLeft(6, '0') + "\0").CopyTo(h, 148);
        return h;
    }

    private static byte[] Block(string text) => [.. Encoding.UTF8.GetBytes(text), .. new byte[(512 - (Encoding.UTF8.GetByteCount(text) % 512)) % 512]];

    [Fact]
    public async Task The_pax_name_of_a_tar_member_counts()
    {
        const string record = "17 path=virus.js\n";
        byte[] tar = [.. TarHeader("pax", 'x', record.Length), .. Block(record), .. TarHeader("note.txt", '0', 2), .. Block("hi"), .. new byte[1024]];
        (await Scan(tar, "a.tar")).Status.Should().Be(ScanStatus.Malicious);
        byte[] fine = [.. TarHeader("pax", 'x', record.Length), .. Block(record.Replace("us.js", "l.txt")), .. TarHeader("note.txt", '0', 2), .. Block("hi"), .. new byte[1024]];
        (await Scan(fine, "a.tar")).Status.Should().Be(ScanStatus.Clean);
    }

    [Fact]
    public async Task The_pax_size_moves_the_next_member()
    {
        // By the header's size (0) the next header would be read from the content, which is no header at all.
        const string record = "12 size=512\n";
        byte[] tar = [.. TarHeader("pax", 'x', record.Length), .. Block(record), .. TarHeader("note.txt", '0', 0), .. new byte[512], .. TarHeader("virus.js", '0', 0), .. new byte[1024]];
        (await Scan(tar, "a.tar")).Findings.Should().Contain(f => f.Path.EndsWith("virus.js", StringComparison.Ordinal));
        byte[] hidden = [.. TarHeader("pax", 'x', record.Length), .. Block(record), .. TarHeader("note.txt", '0', 0), .. TarHeader("skip.txt", '0', 1024), .. TarHeader("virus.js", '0', 0), .. new byte[1024]];
        (await Scan(hidden, "a.tar")).Status.Should().Be(ScanStatus.Malicious);
    }

    [Theory]
    [InlineData('1')]
    [InlineData('2')]
    [InlineData('Z')]
    public async Task Links_and_unknown_members_of_a_tar_become_files_too(char type) =>
        (await Scan([.. TarHeader("virus.js", type, 0), .. new byte[1024]], "a.tar")).Status.Should().Be(ScanStatus.Malicious);

    [Fact]
    public async Task A_tar_without_a_signature_is_a_tar()
    {
        var r = await Scan([.. TarHeader("virus.js", '0', 0, ustar: false), .. new byte[1024]], "a.tar");
        (r.DetectedType, r.Status).Should().Be(("tar", ScanStatus.Malicious));
    }

    [Fact]
    public async Task Bytes_that_are_no_tar_header_are_no_error()
    {
        var noise = Enumerable.Range(0, 600).Select(i => (byte)(0x80 | (i * 37))).ToArray(); // found by fuzzing this very check
        noise[300] = 0; // not text
        (await Scan(noise, "a.bin")).DetectedType.Should().Be("unknown");
    }

    [Fact]
    public async Task A_tar_name_that_cannot_be_read_is_reported()
    {
        (await Scan([.. TarHeader("@LongLink", 'L', 9000), .. new byte[512]], "a.tar")).Findings.Should().Contain(f => f.Code == ScanCodes.ArchiveUnlistable);
    }

    [Fact]
    public async Task Every_block_of_names_in_a_7z_counts()
    {
        static byte[] Names(string n)
        {
            var b = Encoding.Unicode.GetBytes(n + "\0");
            return [0x11, (byte)(b.Length + 1), 0, .. b];
        }

        static byte[] SevenZip(byte[] header)
        {
            var start = new byte[32];
            new byte[] { (byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C, 0, 4 }.CopyTo(start, 0);
            BinaryPrimitives.WriteInt64LittleEndian(start.AsSpan(20), header.Length);
            return [.. start, .. header];
        }

        (await Scan(SevenZip([1, 5, 1, .. Names("a.txt"), .. Names("virus.js"), 0, 0]), "a.7z")).Status.Should().Be(ScanStatus.Malicious);
        (await Scan(SevenZip([1, 5, 1, .. Names("a.txt"), 0, 0]), "a.7z")).Status.Should().Be(ScanStatus.Clean);

        // Many overlapping blocks: the work is bounded and the archive is reported as not readable.
        var hostile = new byte[4 * 1024 * 1024];
        hostile[0] = 1;
        for (var i = 1; i + 4 < 2 * 1024 * 1024; i += 5)
        {
            // 0x11, a size of 1 MB + 1 (0xE0 prefix: 3 more bytes would follow; 0xD0 0x01 0x00 = 0x100001), external = 0
            (hostile[i], hostile[i + 1], hostile[i + 2], hostile[i + 3], hostile[i + 4]) = (0x11, 0xD0, 0x01, 0x00, 0);
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        (await Scan(SevenZip(hostile), "a.7z")).Status.Should().NotBe(ScanStatus.Clean);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Both_names_of_a_gzip_count()
    {
        using var body = new MemoryStream();
        using (var gz = new GZipStream(body, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write("hello"u8);
        }

        var plain = body.ToArray();
        byte[] named = [.. plain[..3], 0x08, .. plain[4..10], .. "note.txt"u8, 0, .. plain[10..]];
        (await Scan(named, "virus.js.gz")).Status.Should().Be(ScanStatus.Malicious);
        (await Scan(named, "other.txt.gz")).Status.Should().Be(ScanStatus.Clean);
    }

    [Theory]
    [InlineData("some text before\n")]
    [InlineData("\0\u0001\u0002")]
    public async Task A_zip_with_something_before_its_first_member_is_read(string before)
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.UTF8.GetBytes(before));
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = zip.CreateEntry("virus.js").Open();
            w.Write("1"u8);
        }

        (await Scan(ms.ToArray(), "a.zip")).Status.Should().NotBe(ScanStatus.Clean);
    }
}
