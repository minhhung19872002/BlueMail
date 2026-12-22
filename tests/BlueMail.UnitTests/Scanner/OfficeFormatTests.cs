using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using BlueMail.Scanner;

namespace BlueMail.UnitTests.Scanner;

/// <summary>Office documents: harmless ones that were refused (BUG-440), macros no name shows (BUG-441), rich text (BUG-442), long files (BUG-443).</summary>
public class OfficeFormatTests
{
    private static async Task<ScanResult> Scan(byte[] data, string name, ScannerPolicy? policy = null) =>
        await new BlueMailScanner(policy).ScanAsync(new MemoryStream(data), name);

    private static byte[] L1(string s) => Encoding.Latin1.GetBytes(s);

    private static byte[] Office(params (string Name, byte[] Data)[] parts)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in parts.Prepend(("[Content_Types].xml", L1("<Types/>"))))
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(data);
            }
        }

        return ms.ToArray();
    }

    private static byte[] Rels(string type, string target, string mode = "External") =>
        L1($"<Relationships><Relationship Id=\"r1\" Type=\"{type}\" Target=\"{target}\" TargetMode=\"{mode}\"/></Relationships>");

    [Theory]
    [InlineData(@"file:///C:\Users\Anna\AppData\Roaming\Microsoft\Templates\Bao%20cao.dotx", ScanStatus.Clean)]
    [InlineData("file:///C:/Templates/a.dotx", ScanStatus.Clean)]
    [InlineData("file:///Users/anna/Library/a.dotx", ScanStatus.Clean)]
    [InlineData("Normal.dotm", ScanStatus.Clean)]
    [InlineData(@"file:///\\fileserver\templates\a.dotx", ScanStatus.Suspicious)]
    [InlineData(@"\\10.0.0.5\templates\a.dotx", ScanStatus.Suspicious)]
    [InlineData("http://evil.test/a.dotm", ScanStatus.Malicious)]
    [InlineData("HTTPS://evil.test/a.dotm", ScanStatus.Malicious)]
    [InlineData("file://evil.test/a.dotm", ScanStatus.Malicious)]
    [InlineData("file:///%5c%5cevil.test@SSL%5ca.dotm", ScanStatus.Malicious)]
    [InlineData(@"\\evil.test\a.dotm", ScanStatus.Malicious)]
    public async Task A_document_may_name_the_template_it_was_made_from(string target, ScanStatus expected)
    {
        const string type = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/attachedTemplate";
        (await Scan(Office(("word/_rels/settings.xml.rels", Rels(type, target))), "a.docx")).Status.Should().Be(expected);
        (await Scan(L1(@"{\rtf1{\*\template " + Uri.UnescapeDataString(target).Replace(@"\", @"\\") + "}text}"), "a.rtf")).Status.Should().Be(expected);
    }

    [Theory]
    [InlineData("http://schemas.microsoft.com/office/2006/relationships/vbaProject")]
    [InlineData("http://schemas.microsoft.com/office/2006/relationships/xlMacrosheet")]
    public async Task Macros_are_found_by_the_relationship_whatever_the_part_is_called(string type)
    {
        var doc = Office(("xl/_rels/workbook.xml.rels", Rels(type, "a.xml", "Internal")), ("xl/a.xml", Cfb([("VBA", [])])));
        var r = await Scan(doc, "a.xlsx");
        r.Findings.Should().ContainSingle(f => f.Code == ScanCodes.OfficeMacro);
    }

    [Fact]
    public async Task A_field_is_found_in_a_part_of_any_name() =>
        (await Scan(Office(("word/main.dat", L1("<w:document xmlns:w='u'><w:instrText>DDEAUTO x</w:instrText></w:document>"))), "a.docx")).Status.Should().Be(ScanStatus.Malicious);

    /// <summary>A compound file with these streams; <paramref name="fill"/> sectors stand between the first directory sector and the rest.</summary>
    private static byte[] Cfb((string Name, byte[] Data)[] streams, int fill = 0)
    {
        const int size = 512;
        var body = new List<byte[]>();
        var next = new List<uint>();
        uint Add(byte[] data, uint? link = null)
        {
            var first = (uint)body.Count;
            var n = Math.Max(1, (data.Length + size - 1) / size);
            for (var i = 0; i < n; i++)
            {
                var sector = new byte[size];
                data.AsSpan(Math.Min(data.Length, i * size), Math.Min(size, Math.Max(0, data.Length - (i * size)))).CopyTo(sector);
                body.Add(sector);
                next.Add(i < n - 1 ? (uint)body.Count : link ?? 0xFFFFFFFE);
            }

            return first;
        }

        byte[] Entry(string name, byte type, uint start, long length)
        {
            var e = new byte[128];
            var n = Encoding.Unicode.GetBytes(name + "\0");
            n.CopyTo(e, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(0x40), (ushort)n.Length);
            e[0x42] = type;
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(0x74), start);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(0x78), (uint)length);
            return e;
        }

        // Small streams in the mini stream, large ones in sectors.
        var mini = new List<byte>();
        var miniFat = new List<uint>();
        var entries = new List<byte[]>();
        foreach (var (name, data) in streams)
        {
            if (data.Length >= 4096)
            {
                entries.Add(Entry(name, 2, Add(data), data.Length));
                continue;
            }

            var start = (uint)miniFat.Count;
            for (var i = 0; i < data.Length; i += 64)
            {
                mini.AddRange(data.AsSpan(i, Math.Min(64, data.Length - i)).ToArray().Concat(new byte[64]).Take(64));
                miniFat.Add(i + 64 < data.Length ? (uint)miniFat.Count + 1 : 0xFFFFFFFE);
            }

            entries.Add(Entry(name, data.Length == 0 ? (byte)1 : (byte)2, start, data.Length));
        }

        var root = Entry("Root Entry", 5, mini.Count > 0 ? Add([.. mini]) : 0xFFFFFFFE, mini.Count);
        var miniFatStart = miniFat.Count == 0 ? 0xFFFFFFFE : Add([.. miniFat.SelectMany(BitConverter.GetBytes), .. Enumerable.Repeat((byte)0xFF, 512 - (miniFat.Count * 4 % 512))]);
        if (fill > 0)
        {
            Add(new byte[fill * size]);
        }

        // The entries stand in a second directory sector, after the filling.
        var directory = Add([.. root], (uint)body.Count + 1);
        foreach (var four in entries.Chunk(4))
        {
            var last = four[^1] == entries[^1];
            Add([.. four.SelectMany(e => e)], last ? null : (uint)body.Count + 1);
        }

        var fatSectors = 0;
        var difatSectors = 0;
        while ((body.Count + fatSectors + difatSectors) > fatSectors * 128)
        {
            fatSectors++;
            difatSectors = fatSectors > 109 ? (fatSectors - 109 + 126) / 127 : 0;
        }

        var fatStart = body.Count;
        next.AddRange(Enumerable.Repeat(0xFFFFFFFD, fatSectors));
        next.AddRange(Enumerable.Repeat(0xFFFFFFFC, difatSectors));
        while (next.Count < fatSectors * 128)
        {
            next.Add(0xFFFFFFFF);
        }

        var header = new byte[size];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x1E), 9);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x2C), (uint)fatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x30), directory);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x3C), miniFatStart);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x44), difatSectors > 0 ? (uint)(fatStart + fatSectors) : 0xFFFFFFFE);
        for (var i = 0; i < 109; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x4C + (i * 4)), i < fatSectors ? (uint)(fatStart + i) : 0xFFFFFFFF);
        }

        var difat = new List<byte[]>();
        for (var d = 0; d < difatSectors; d++)
        {
            var sector = new byte[size];
            for (var i = 0; i < 127; i++)
            {
                var k = 109 + (d * 127) + i;
                BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(i * 4), k < fatSectors ? (uint)(fatStart + k) : 0xFFFFFFFF);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(508), d < difatSectors - 1 ? (uint)(fatStart + fatSectors + d + 1) : 0xFFFFFFFE);
            difat.Add(sector);
        }

        return [.. header, .. body.SelectMany(b => b), .. next.SelectMany(BitConverter.GetBytes), .. difat.SelectMany(b => b)];
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20_000)] // 10 MB: the directory lies beyond the 109 FAT sectors the header lists
    public async Task Macros_are_found_in_a_document_of_any_size(int fill)
    {
        (await Scan(Cfb([("WordDocument", [1]), ("_VBA_PROJECT", [])], fill), "a.doc")).Findings.Should().ContainSingle().Which.Code.Should().Be(ScanCodes.OfficeMacro);
        (await Scan(Cfb([("WordDocument", [1])], fill), "a.doc")).Status.Should().Be(ScanStatus.Clean);
    }

    private static byte[] Record(ushort type, params byte[] data) => [(byte)type, (byte)(type >> 8), (byte)data.Length, (byte)(data.Length >> 8), .. data];

    private static byte[] Workbook(byte sheet, int before, ushort first = 0x0809) =>
        [.. Record(first, new byte[16]), .. Enumerable.Range(0, before).SelectMany(_ => Record(0x31, new byte[30])),
            .. Record(0x85, 0, 0, 0, 0, 0, 0, 1, 0, (byte)'A'), .. Record(0x85, 0, 0, 0, 0, 0, sheet, 1, 0, (byte)'B'), .. Record(0x0A)];

    [Theory]
    [InlineData(1, 3)] // in the mini stream
    [InlineData(1, 500)] // in sectors, records across their ends
    [InlineData(0, 3)]
    [InlineData(0, 500)]
    public async Task Excel_4_macro_sheets_are_macros(byte sheet, int before)
    {
        var r = await Scan(Cfb([("Workbook", Workbook(sheet, before))]), "a.xls");
        r.Findings.Select(f => f.Code).Should().Equal(sheet == 1 ? [ScanCodes.OfficeMacro] : []);
    }

    [Fact]
    public async Task An_encrypted_workbook_is_named_as_such() =>
        (await Scan(Cfb([("Workbook", Workbook(0, 3, first: 0x2F))]), "a.xls")).Findings.Should().ContainSingle().Which.Code.Should().Be(ScanCodes.EncryptedArchive);

    [Theory]
    [InlineData(1, 6)]
    [InlineData(1, 505)] // across two sectors
    [InlineData(0, 505)]
    public async Task A_presentation_says_itself_whether_it_has_macros(byte has, int at)
    {
        var ppt = new byte[8000];
        new byte[] { 0x02, 0, 0, 0x04, 0x0C, 0, 0, 0, 9, 0, 0, 0, has, 0, 0, 0, 2, 0, 0, 0 }.CopyTo(ppt, at);
        (await Scan(Cfb([("PowerPoint Document", ppt)]), "a.ppt")).Findings.Select(f => f.Code).Should().Equal(has == 1 ? [ScanCodes.OfficeMacro] : []);
    }

    [Theory]
    [InlineData(@"{\rt{\*\template http://evil.test/a}}", ScanStatus.Malicious)]
    [InlineData(@"{\rtf1{\*\template {\u104\'68\u116 ?\u116 ?p:}//evil.test/a}}", ScanStatus.Malicious)]
    [InlineData(@"{\rtf1{\*\template\uc0\u104\u116\u116\u112\u58\u47\u47\u101\u46\u116}}", ScanStatus.Malicious)]
    [InlineData(@"{\rtf1{\field{\*\fldinst {\b DD}{EAUTO c:\\x}}{\fldrslt x}}}", ScanStatus.Malicious)]
    [InlineData(@"{\rtf1{\field{\*\fldinst HYPERLINK ""http://a.test""}{\fldrslt DDE x}}}", ScanStatus.Clean)]
    [InlineData(@"{\rtf1{\object\objemb{\*\objdata 0105}}}", ScanStatus.Suspicious)]
    [InlineData(@"{\rtf1 plain http://a.test}", ScanStatus.Clean)]
    public async Task Rich_text_is_looked_at(string rtf, ScanStatus expected) => (await Scan(L1(rtf), "a.doc")).Status.Should().Be(expected);

    [Fact]
    public async Task Hostile_rich_text_takes_little_time()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Scan(L1(@"{\rtf1" + string.Concat(Enumerable.Repeat(@"{\template ", 1_000_000))), "a.rtf");
        await Scan(L1(@"{\rtf1" + string.Concat(Enumerable.Repeat(@"\fldinst\u1 }", 800_000))), "a.rtf");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    private static readonly ScannerPolicy Short = ScannerPolicy.Default with { MaxInspectBytes = 64 * 1024 };

    [Fact]
    public async Task What_lies_beyond_the_inspected_length_is_not_called_clean()
    {
        var noise = new byte[200_000];
        new Random(1).NextBytes(noise);
        var text = L1(Convert.ToBase64String(noise).Replace("+", " ").Replace("/", " "));

        // A PDF is read to its end, where the catalog is.
        byte[] pdf = [.. L1("%PDF-1.7\n1 0 obj<<>>stream\n"), .. noise, .. L1("\nendstream endobj\n")];
        (await Scan([.. pdf, .. L1("2 0 obj<</OpenAction<</S/JavaScript/JS(x)>>>>endobj")], "a.pdf", Short)).Status.Should().Be(ScanStatus.Malicious);
        (await Scan([.. pdf, .. L1("2 0 obj<</Type/Catalog>>endobj")], "a.pdf", Short)).Status.Should().Be(ScanStatus.Clean);

        (await Scan([.. L1("<html>"), .. text, .. L1("<script>1</script>")], "a.html", Short)).Status.Should().Be(ScanStatus.Suspicious);
        (await Scan(Office(("word/document.xml", [.. L1("<w:document xmlns:w='u'><w:t>"), .. text, .. L1("</w:t></w:document>")])), "a.docx", Short))
            .Findings.Should().ContainSingle().Which.Code.Should().Be(ScanCodes.TooLarge);
        (await Scan(Office(("xl/worksheets/sheet1.xml", [.. L1("<worksheet><t>"), .. text, .. L1("</t></worksheet>")])), "a.xlsx", Short)).Status
            .Should().Be(ScanStatus.Clean, "large tables are common and hold no fields");
    }
}
