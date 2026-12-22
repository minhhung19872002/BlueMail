using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace BlueMail.Scanner;

/// <summary>
/// OLE2 / Compound File Binary (MS-CFB) directory reader: lists stream and storage names, which is enough to
/// see VBA projects (.doc/.xls/.ppt), MSI installers and embedded OLE packages (layer 4).
/// </summary>
internal static class CompoundFile
{
    private static readonly Guid MsiClsid = new("000C1084-0000-0000-C000-000000000046");

    public sealed record Directory(IReadOnlyList<string> Names, bool IsMsi);

    public static Directory? Read(byte[] data)
    {
        if (data.Length < 512 || !data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
        {
            return null;
        }

        var sectorShift = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x1E));
        if (sectorShift is not (9 or 12))
        {
            return null;
        }

        var sectorSize = 1 << sectorShift;
        var fatSectors = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x2C)), 109u);
        var firstDir = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x30));
        long SectorOffset(uint s) => (long)(s + 1) * sectorSize;

        var fat = new List<uint>();
        for (var i = 0; i < fatSectors; i++)
        {
            var fs = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x4C + (i * 4)));
            var off = SectorOffset(fs);
            if (off + sectorSize > data.Length)
            {
                break;
            }

            for (var j = 0; j < sectorSize; j += 4)
            {
                fat.Add(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)off + j)));
            }
        }

        var names = new List<string>();
        var isMsi = false;
        var sector = firstDir;
        var guard = 0;
        while (sector < 0xFFFFFFFA && guard++ < 10_000)
        {
            var off = SectorOffset(sector);
            if (off + sectorSize > data.Length)
            {
                break;
            }

            for (var e = 0; e < sectorSize; e += 128)
            {
                var entry = data.AsSpan((int)off + e, 128);
                var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x40..]);
                var type = entry[0x42];
                if (type == 0 || nameLen is < 2 or > 64)
                {
                    continue;
                }

                var name = Encoding.Unicode.GetString(entry[..(nameLen - 2)]);
                names.Add(name);
                if (type == 5 && new Guid(entry.Slice(0x50, 16)) == MsiClsid)
                {
                    isMsi = true;
                }
            }

            sector = sector < fat.Count ? fat[(int)sector] : 0xFFFFFFFE; // follow the chain; loops are bounded by the guard
        }

        return new Directory(names, isMsi);
    }

    public static bool HasMacros(Directory d) =>
        d.Names.Any(n => n.Equals("VBA", StringComparison.OrdinalIgnoreCase) || n.Equals("_VBA_PROJECT", StringComparison.OrdinalIgnoreCase)
                         || n.Equals("_VBA_PROJECT_CUR", StringComparison.OrdinalIgnoreCase) || n.Equals("Macros", StringComparison.OrdinalIgnoreCase)
                         || n.Equals("VBA_PROJECT", StringComparison.OrdinalIgnoreCase));

    public static bool HasEmbeddedPackage(Directory d) => d.Names.Any(n => n.EndsWith("Ole10Native", StringComparison.Ordinal));
}

/// <summary>Office Open XML parts (layer 4): macros, external template/object relationships, DDE fields.</summary>
internal static partial class OfficeOpenXml
{
    public static bool IsMacroPart(string name) =>
        name.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase) || name.EndsWith("vbaData.xml", StringComparison.OrdinalIgnoreCase);

    /// <summary>The elements of a part, read as XML: Office takes any quotes, prefix, entity or encoding (BUG-438). False when it is not XML.</summary>
    private static bool Walk(byte[] part, Action<XmlReader> element)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(part, writable: false), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, CheckCharacters = false,
            });
            while (reader.Read())
            {
                element(reader);
            }

            return true;
        }
        catch (Exception e) when (e is XmlException or ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    public static List<ScanFinding> AnalyzeRelationships(string path, byte[] part)
    {
        var findings = new List<ScanFinding>();
        var read = Walk(part, r =>
        {
            if (r.NodeType == XmlNodeType.Element && r.LocalName == "Relationship" && findings.Count < 1000
                && string.Equals(r.GetAttribute("TargetMode")?.Trim(), "External", StringComparison.OrdinalIgnoreCase)
                && Relationship(path, r.GetAttribute("Type") ?? "", r.GetAttribute("Target")) is { } f)
            {
                findings.Add(f);
            }
        });
        return read ? findings : [.. findings, .. AnalyzeRelationshipText(path, Encoding.UTF8.GetString(part))];
    }

    private static ScanFinding? Relationship(string path, string type, string? target) =>
        type.EndsWith("/attachedTemplate", StringComparison.OrdinalIgnoreCase) ? new ScanFinding(ScanCodes.OfficeRemoteTemplate, ScanStatus.Malicious, path, target)
        : type.EndsWith("/oleObject", StringComparison.OrdinalIgnoreCase) || type.EndsWith("/frame", StringComparison.OrdinalIgnoreCase)
          || type.EndsWith("/subDocument", StringComparison.OrdinalIgnoreCase) ? new ScanFinding(ScanCodes.OfficeExternalObject, ScanStatus.Suspicious, path, target)
        : null;

    private static IEnumerable<ScanFinding> AnalyzeRelationshipText(string path, string xml)
    {
        foreach (Match m in RelationshipRegex().Matches(xml))
        {
            var rel = m.Value;
            if (!rel.Contains("TargetMode=\"External\"", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rel.Contains("/attachedTemplate", StringComparison.OrdinalIgnoreCase))
            {
                yield return new ScanFinding(ScanCodes.OfficeRemoteTemplate, ScanStatus.Malicious, path, Target(rel));
            }
            else if (rel.Contains("/oleObject", StringComparison.OrdinalIgnoreCase) || rel.Contains("/frame", StringComparison.OrdinalIgnoreCase)
                     || rel.Contains("/subDocument", StringComparison.OrdinalIgnoreCase))
            {
                yield return new ScanFinding(ScanCodes.OfficeExternalObject, ScanStatus.Suspicious, path, Target(rel));
            }
        }
    }

    public static IEnumerable<ScanFinding> AnalyzeDocumentPart(string path, byte[] part)
    {
        // A field's code may be split over many runs: put together between the marks of the field.
        var dde = false;
        var code = new StringBuilder();
        var inCode = false;
        void Judge()
        {
            dde |= DdeFieldRegex().IsMatch(code.ToString());
            code.Clear();
        }

        var read = Walk(part, r =>
        {
            if (r.NodeType == XmlNodeType.Element)
            {
                inCode = r.LocalName == "instrText" && !r.IsEmptyElement;
                switch (r.LocalName)
                {
                    case "ddeLink":
                        dde = true;
                        break;
                    case "fldChar":
                        Judge();
                        break;
                    case "fldSimple":
                        while (r.MoveToNextAttribute())
                        {
                            dde |= r.LocalName == "instr" && DdeFieldRegex().IsMatch(r.Value.Length > 64 ? r.Value[..64] : r.Value);
                        }

                        break;
                }
            }
            else if (r.NodeType == XmlNodeType.EndElement)
            {
                inCode &= r.LocalName != "instrText";
            }
            else if (inCode && code.Length < 4096 && r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
            {
                var text = r.Value;
                if (code.Length > 0 || !string.IsNullOrWhiteSpace(text))
                {
                    code.Append(text.Length > 4096 ? text.TrimStart()[..Math.Min(4096, text.TrimStart().Length)] : text);
                }
            }
        });
        Judge();
        var xml = read ? "" : Encoding.UTF8.GetString(part);
        if (dde || (!read && (DdeRegex().IsMatch(xml) || xml.Contains("<ddeLink", StringComparison.OrdinalIgnoreCase))))
        {
            yield return new ScanFinding(ScanCodes.OfficeDde, ScanStatus.Malicious, path);
        }
    }

    [GeneratedRegex("^\\s*DDE(?:AUTO)?\\b", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex DdeFieldRegex();

    private static string? Target(string rel)
    {
        var m = TargetRegex().Match(rel);
        return m.Success ? m.Groups[1].Value : null;
    }

    // Parts of up to 32 MB from strangers: without backtracking, linear when a tag never closes (BUG-166).
    [GeneratedRegex("<Relationship\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex RelationshipRegex();

    [GeneratedRegex("Target=\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex TargetRegex();

    // DDE / DDEAUTO field codes in a part that is not well-formed XML.
    [GeneratedRegex("(?:instr(?:Text)?[^>]*>|w:instr=\")\\s*DDE(?:AUTO)?\\b", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex DdeRegex();
}

/// <summary>
/// PDF actions (layer 5). Names are de-obfuscated (#xx escapes) and compressed streams are read. Images fill most of a PDF with
/// bytes that say nothing: a short name counts only with the value it needs after it ("/JS (…", "/AA &lt;&lt;"). The bare "/JS" and
/// "/AA" stood by chance in 9 of 20 clean files of 20 MB, which were refused (BUG-437).
/// </summary>
internal static partial class PdfAnalyzer
{
    private sealed class Seen
    {
        public bool Script, Automatic, Launch, Embedded;
        public readonly HashSet<string> BlockedFiles = new(StringComparer.Ordinal);
    }

    public static List<ScanFinding> Analyze(string path, byte[] pdf, Func<string, bool> isBlockedName, int maxInflate)
    {
        var seen = new Seen();
        var window = new Window(text => Look(seen, text, isBlockedName));
        window.Write(pdf);
        window.End();
        var complete = ReadStreams(pdf, maxInflate, window);

        var findings = new List<ScanFinding>();
        if (seen.Script)
        {
            findings.Add(new ScanFinding(ScanCodes.PdfJavaScript, seen.Automatic ? ScanStatus.Malicious : ScanStatus.Suspicious, path,
                seen.Automatic ? "script runs automatically on open" : null));
        }

        if (seen.Launch)
        {
            findings.Add(new ScanFinding(ScanCodes.PdfLaunch, ScanStatus.Malicious, path));
        }

        if (seen.Embedded)
        {
            findings.AddRange(seen.BlockedFiles.Select(name => new ScanFinding(ScanCodes.PdfEmbeddedExecutable, ScanStatus.Malicious, path + "/" + name)));
        }

        if (!complete)
        {
            findings.Add(new ScanFinding(ScanCodes.ArchiveUnreadable, ScanStatus.Suspicious, path, "more compressed data than is read"));
        }

        return findings;
    }

    private delegate void Reader(ReadOnlySpan<byte> text);

    /// <summary>
    /// Text looked at a megabyte at a time, each piece with the end of the one before: a PDF of 100 KB that inflates to 32 MB took
    /// over 200 MB as one text, and counts as a small file in the scanner's memory budget.
    /// </summary>
    private sealed class Window(Reader look)
    {
        private const int Overlap = 4096;
        private readonly byte[] _buffer = new byte[1024 * 1024];
        private int _count;

        /// <summary>Bytes written since the last <see cref="End"/>.</summary>
        public long Total { get; private set; }

        public void Write(ReadOnlySpan<byte> data)
        {
            Total += data.Length;
            while (data.Length > 0)
            {
                var n = Math.Min(data.Length, _buffer.Length - _count);
                data[..n].CopyTo(_buffer.AsSpan(_count));
                _count += n;
                data = data[n..];
                if (_count == _buffer.Length)
                {
                    look(_buffer);
                    _buffer.AsSpan(_count - Overlap).CopyTo(_buffer);
                    _count = Overlap;
                }
            }
        }

        public void End()
        {
            look(_buffer.AsSpan(0, _count));
            (_count, Total) = (0, 0);
        }
    }

    private static void Look(Seen seen, ReadOnlySpan<byte> data, Func<string, bool> isBlockedName)
    {
        var text = NormalizeNames(Encoding.Latin1.GetString(data));
        seen.Script |= JsRegex().IsMatch(text);
        seen.Automatic |= text.Contains("/OpenAction", StringComparison.Ordinal) || AutomaticRegex().IsMatch(text);
        seen.Launch |= text.Contains("/Launch", StringComparison.Ordinal);
        seen.Embedded |= text.Contains("/EmbeddedFile", StringComparison.Ordinal);
        foreach (Match m in FileSpecRegex().Matches(text))
        {
            if (seen.BlockedFiles.Count < 100 && isBlockedName(m.Groups[1].Value))
            {
                seen.BlockedFiles.Add(m.Groups[1].Value);
            }
        }
    }

    /// <summary>"/J#61vaScript" -> "/JavaScript" (PDF 7.3.5 name escapes, a common obfuscation).</summary>
    internal static string NormalizeNames(string s) => NameEscapeRegex().Replace(s, m =>
        ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    /// <summary>
    /// Every stream that inflates, whatever its dictionary says (an escaped or distant /FlateDecode hid it, BUG-438), through ASCIIHex or
    /// ASCII85 where the dictionary names them. A damaged end keeps what came before it, as readers do. False when the work allowed
    /// (what is read and what comes out) did not suffice.
    /// </summary>
    private static bool ReadStreams(byte[] pdf, int maxInflate, Window window)
    {
        var output = 4L * maxInflate;
        var input = 4L * pdf.Length + 1024 * 1024;
        var end = 0; // of the stream before
        for (var pos = 0; pdf.AsSpan(pos).IndexOf("stream"u8) is >= 0 and var at;)
        {
            var s = pos + at;
            pos = s + 6;
            if (s >= 3 && pdf.AsSpan(s - 3, 3).SequenceEqual("end"u8))
            {
                end = pos;
                continue;
            }

            var start = pos;
            while (start < pdf.Length && start < pos + 16 && pdf[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                start++;
            }

            var from = Math.Max(end, s - 4096);
            var dict = NormalizeNames(Encoding.Latin1.GetString(pdf, from, s - from));
            var body = (Data: pdf, Start: start, Length: pdf.Length - start);
            if (dict.Contains("ASCIIHexDecode", StringComparison.Ordinal) || dict.Contains("/AHx", StringComparison.Ordinal))
            {
                var plain = Hex(pdf.AsSpan(start), maxInflate);
                body = (plain, 0, plain.Length);
                input -= 2L * plain.Length;
            }
            else if (dict.Contains("ASCII85Decode", StringComparison.Ordinal) || dict.Contains("/A85", StringComparison.Ordinal))
            {
                var plain = Ascii85(pdf.AsSpan(start), maxInflate);
                body = (plain, 0, plain.Length);
                input -= 2L * plain.Length;
            }

            if (!ReferenceEquals(body.Data, pdf) && body.Length > 0)
            {
                window.Write(body.Data);
                window.End();
            }

            // A zlib header: deflate, and the check of its two bytes (RFC 1950).
            if (body.Length > 2 && (body.Data[body.Start] & 0x0F) == 8 && ((body.Data[body.Start] << 8) | body.Data[body.Start + 1]) % 31 == 0)
            {
                // The deflate data after the two bytes: the checksum at the end is not asked, as readers do not refuse a wrong one.
                using var source = new MemoryStream(body.Data, body.Start + 2, body.Length - 2, writable: false);
                var most = Math.Min(maxInflate, output);
                if (!Inflate(source, window, most, 16 * 1024))
                {
                    // Damaged somewhere in the last block read: once more, byte by byte from there, for all that comes before the damage.
                    input -= source.Position;
                    source.Position = 0;
                    Inflate(source, window, most, 1);
                }

                output -= window.Total;
                input -= source.Position;
                window.End();
            }

            if (output <= 0 || input <= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Adds to <paramref name="result"/> what comes after the bytes it got; false when the data is damaged.</summary>
    private static bool Inflate(Stream source, Window result, long max, int step)
    {
        try
        {
            using var z = new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true);
            var buf = new byte[16 * 1024];
            for (var skip = result.Total; skip > 0;)
            {
                var k = z.Read(buf, 0, (int)Math.Min(buf.Length, skip));
                if (k == 0)
                {
                    return true;
                }

                skip -= k;
            }

            int n;
            while (result.Total < max && (n = z.Read(buf, 0, step)) > 0)
            {
                result.Write(buf.AsSpan(0, n));
            }

            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException) // ZLibException is an IOException (BUG-073)
        {
            return false;
        }
    }

    private static byte[] Hex(ReadOnlySpan<byte> s, int max)
    {
        var result = new List<byte>();
        var high = -1;
        foreach (var c in s)
        {
            if (c == '>' || result.Count >= max)
            {
                break;
            }

            if (!char.IsAsciiHexDigit((char)c))
            {
                continue;
            }

            var v = Convert.ToInt32(((char)c).ToString(), 16);
            if (high < 0)
            {
                high = v;
            }
            else
            {
                result.Add((byte)((high << 4) | v));
                high = -1;
            }
        }

        return [.. result];
    }

    private static byte[] Ascii85(ReadOnlySpan<byte> s, int max)
    {
        var result = new List<byte>();
        var (count, value) = (0, 0L);
        foreach (var c in s)
        {
            if (c == '~' || result.Count >= max)
            {
                break;
            }

            if (c == 'z' && count == 0)
            {
                result.AddRange([0, 0, 0, 0]);
            }
            else if (c is >= (byte)'!' and <= (byte)'u')
            {
                value = value * 85 + (c - '!');
                if (++count == 5)
                {
                    result.AddRange([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
                    (count, value) = (0, 0);
                }
            }
        }

        if (count > 1)
        {
            for (var i = count; i < 5; i++)
            {
                value = value * 85 + 84;
            }

            for (var i = 0; i < count - 1; i++)
            {
                result.Add((byte)(value >> (24 - (8 * i))));
            }
        }

        return [.. result];
    }

    [GeneratedRegex("#([0-9A-Fa-f]{2})")]
    private static partial Regex NameEscapeRegex();

    // The value of /JS is a string or a reference to a stream; comments may stand between.
    [GeneratedRegex("/JavaScript\\b|/JS(?:\\s|%[^\\r\\n]*[\\r\\n])*(?:\\(|<|[0-9]{1,10}\\s+[0-9]{1,5}\\s+R\\b)", RegexOptions.NonBacktracking)]
    private static partial Regex JsRegex();

    [GeneratedRegex("/AA(?:\\s|%[^\\r\\n]*[\\r\\n])*(?:<<|[0-9]{1,10}\\s+[0-9]{1,5}\\s+R\\b)", RegexOptions.NonBacktracking)]
    private static partial Regex AutomaticRegex();

    [GeneratedRegex("/(?:UF|F)\\s*\\(([^)]{1,255})\\)")]
    private static partial Regex FileSpecRegex();
}

/// <summary>HTML and SVG attachments (layer 6).</summary>
internal static partial class HtmlAnalyzer
{
    public static List<ScanFinding> Analyze(string path, string text, bool isSvg)
    {
        var findings = new List<ScanFinding>();
        var lower = text.ToLowerInvariant();
        var hasScript = lower.Contains("<script", StringComparison.Ordinal) || EventHandlerRegex().IsMatch(text) || lower.Contains("javascript:", StringComparison.Ordinal);
        if (isSvg && hasScript)
        {
            findings.Add(new ScanFinding(ScanCodes.SvgScript, ScanStatus.Malicious, path));
            return findings;
        }

        // HTML smuggling: a large embedded payload assembled into a Blob/data URL and handed to the user as a download.
        var bigBlob = HasLongBase64Run(text);
        var assembles = lower.Contains("atob(", StringComparison.Ordinal) || lower.Contains("new blob", StringComparison.Ordinal) || lower.Contains("uint8array", StringComparison.Ordinal);
        var delivers = lower.Contains(".download", StringComparison.Ordinal) || lower.Contains("download=", StringComparison.Ordinal) || lower.Contains("mssaveoropenblob", StringComparison.Ordinal)
                       || lower.Contains("createobjecturl", StringComparison.Ordinal);
        if (bigBlob && assembles && delivers)
        {
            findings.Add(new ScanFinding(ScanCodes.HtmlSmuggling, ScanStatus.Malicious, path));
        }

        // Credential phishing page: a form posting a password field to another site.
        if (lower.Contains("type=\"password\"", StringComparison.Ordinal) || lower.Contains("type='password'", StringComparison.Ordinal) || lower.Contains("type=password", StringComparison.Ordinal))
        {
            var action = FormActionRegex().Match(text);
            if (action.Success && action.Groups[1].Value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new ScanFinding(ScanCodes.HtmlCredentialForm, ScanStatus.Malicious, path, action.Groups[1].Value));
            }
        }

        if (hasScript && findings.Count == 0)
        {
            findings.Add(new ScanFinding(ScanCodes.HtmlScript, ScanStatus.Suspicious, path));
        }

        return findings;
    }

    [GeneratedRegex("[\\s/\"']on[a-z]{3,20}\\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex EventHandlerRegex();

    /// <summary>
    /// A run of at least 4000 base64 characters (was "[A-Za-z0-9+/]{4000,}={0,2}"): one pass instead of about 0.3 s per MB of
    /// near-miss runs, on parts of up to 32 MB (BUG-166).
    /// </summary>
    internal static bool HasLongBase64Run(string text)
    {
        var run = 0;
        foreach (var c in text)
        {
            run = char.IsAsciiLetterOrDigit(c) || c is '+' or '/' ? run + 1 : 0;
            if (run >= 4000)
            {
                return true;
            }
        }

        return false;
    }


    [GeneratedRegex("<form\\b[^>]*\\baction\\s*=\\s*[\"']?([^\"'\\s>]+)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex FormActionRegex();
}
