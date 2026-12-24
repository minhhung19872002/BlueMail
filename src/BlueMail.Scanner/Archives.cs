using System.Buffers.Binary;
using System.Text;

namespace BlueMail.Scanner;

/// <summary>A file inside an archive as listed by its directory (content may not be available).</summary>
internal sealed record ArchiveEntry(string Name, long Size, bool Encrypted);

/// <summary>
/// Directory listing of archive formats the BCL cannot open (PROMPT 2.6.4 layer 3): names, sizes and the
/// encryption flag are enough to apply the blocked-type rules to their contents.
/// </summary>
internal static class ArchiveListing
{
    /// <summary>Largest tar member size taken seriously (1 TiB); bigger values are corrupt headers.</summary>
    private const long MaxTarEntryBytes = 1L << 40;

    public const int MaxEntries = 100_000;

    /// <summary>Largest long-name or pax record read; a real one has a few hundred bytes.</summary>
    private const int MaxTarNameBytes = 1024 * 1024;

    /// <summary>
    /// TAR (POSIX ustar and pax, GNU long names). <paramref name="complete"/> is false when a name could not be read: the list may
    /// then lack what an extractor writes.
    /// </summary>
    public static List<ArchiveEntry> Tar(Stream s, int maxEntries, out bool complete)
    {
        complete = true;
        var list = new List<ArchiveEntry>();
        var header = new byte[512];
        string? longName = null;
        long? paxSize = null;
        var zeroBlocks = 0;
        while (list.Count < maxEntries && ReadBlock(s, header))
        {
            if (header.All(b => b == 0))
            {
                if (++zeroBlocks == 2)
                {
                    break;
                }

                continue;
            }

            zeroBlocks = 0;
            var name = CString(header.AsSpan(0, 100));
            var prefix = header.AsSpan(257, 5).SequenceEqual("ustar"u8) ? CString(header.AsSpan(345, 155)) : "";
            var size = Octal(header.AsSpan(124, 12));
            if (size is < 0 or > MaxTarEntryBytes)
            {
                break; // impossible size (e.g. GNU base-256 garbage): stop listing, keep what was read (BUG-068)
            }

            var type = (char)header[156];
            if (type is 'L' or 'x')
            {
                // The name of the next member: extractors use it, not the one in that member's header (BUG-435).
                var data = new byte[Math.Min(size, MaxTarNameBytes)];
                if (size > data.Length || !ReadExact(s, data))
                {
                    complete = false;
                    break;
                }

                if (type == 'L')
                {
                    longName = CString(data);
                }
                else
                {
                    Pax(data, ref longName, ref paxSize);
                }

                Skip(s, Padded(size) - size);
                continue;
            }

            if (type is not ('g' or 'K') && paxSize is { } real)
            {
                if (real is < 0 or > MaxTarEntryBytes)
                {
                    complete = false;
                    break;
                }

                size = real;
            }

            // Every member that becomes a file, links and unknown types too (extractors write those as files).
            if (type is not ('3' or '4' or '5' or '6' or 'g' or 'K' or 'V'))
            {
                list.Add(new ArchiveEntry(longName ?? (prefix.Length > 0 ? prefix + "/" + name : name), size, false));
            }

            if (type is not ('g' or 'K'))
            {
                (longName, paxSize) = (null, null);
            }

            Skip(s, Padded(size));
        }

        return list;
    }

    private static long Padded(long size) => (size + 511) / 512 * 512;

    /// <summary>pax records ("length key=value\n", POSIX.1-2001): the path and the size replace those of the next header.</summary>
    private static void Pax(ReadOnlySpan<byte> data, ref string? path, ref long? size)
    {
        while (data.IndexOf((byte)' ') is > 0 and <= 10 and var space
               && int.TryParse(data[..space], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var length)
               && length > space + 1 && length <= data.Length)
        {
            var record = data[(space + 1)..length].TrimEnd((byte)'\n');
            if (record.StartsWith("path="u8))
            {
                path = Encoding.UTF8.GetString(record[5..]);
            }
            else if (record.StartsWith("size="u8))
            {
                size = long.TryParse(record[5..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : -1;
            }

            data = data[length..];
        }
    }

    /// <summary>Whether a block is a tar header by its checksum: archives older than ustar have no signature.</summary>
    public static bool IsTarHeader(ReadOnlySpan<byte> block)
    {
        if (block.Length < 512 || block[0] == 0 || block[148] >= 0x80) // the checksum is always written in digits
        {
            return false;
        }

        long sum = 8 * ' ';
        for (var i = 0; i < 512; i++)
        {
            sum += i is >= 148 and < 156 ? 0 : block[i];
        }

        return Octal(block.Slice(148, 8)) == sum;
    }

    private static bool ReadBlock(Stream s, byte[] block)
    {
        var read = 0;
        while (read < block.Length)
        {
            var n = s.Read(block, read, block.Length - read);
            if (n == 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }

    private static void Skip(Stream s, long count)
    {
        if (count <= 0)
        {
            return;
        }

        if (s.CanSeek)
        {
            s.Seek(Math.Min(count, s.Length - s.Position), SeekOrigin.Current);
            return;
        }

        var buf = new byte[8192];
        while (count > 0)
        {
            var n = s.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n == 0)
            {
                return;
            }

            count -= n;
        }
    }

    private static string CString(ReadOnlySpan<byte> b)
    {
        var end = b.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? b : b[..end]);
    }

    private static long Octal(ReadOnlySpan<byte> b)
    {
        if ((b[0] & 0x80) != 0)
        {
            return (long)BinaryPrimitives.ReadUInt64BigEndian(b[4..]); // GNU base-256 size
        }

        long v = 0;
        var started = false;
        foreach (var c in b)
        {
            if (c is >= (byte)'0' and <= (byte)'7')
            {
                v = (v * 8) + (c - '0');
                started = true;
            }
            else if (started)
            {
                break; // terminator (space or NUL) after the digits
            }
        }

        return v;
    }

    /// <summary>Original file name stored in a gzip header (RFC 1952 FNAME), if any.</summary>
    public static string? GzipName(ReadOnlySpan<byte> head)
    {
        if (head.Length < 10 || head[0] != 0x1F || head[1] != 0x8B)
        {
            return null;
        }

        var flags = head[3];
        var p = 10;
        if ((flags & 0x04) != 0)
        {
            if (p + 2 > head.Length)
            {
                return null;
            }

            p += 2 + BinaryPrimitives.ReadUInt16LittleEndian(head[p..]);
        }

        if ((flags & 0x08) == 0 || p >= head.Length)
        {
            return null;
        }

        var end = head[p..].IndexOf((byte)0);
        return end < 0 ? null : Encoding.Latin1.GetString(head.Slice(p, end));
    }

    /// <summary>RAR 4.x and 5.x file headers. <paramref name="headersEncrypted"/> when names are not readable.</summary>
    public static List<ArchiveEntry> Rar(Stream s, int maxEntries, out bool headersEncrypted)
    {
        headersEncrypted = false;
        var sig = new byte[8];
        if (s.Read(sig, 0, 7) < 7)
        {
            return [];
        }

        if (sig[6] == 0x01)
        {
            s.ReadByte(); // RAR5 signature has an 8th byte (0x00)
            return Rar5(s, maxEntries, out headersEncrypted);
        }

        return Rar4(s, maxEntries, out headersEncrypted);
    }

    private static List<ArchiveEntry> Rar4(Stream s, int maxEntries, out bool headersEncrypted)
    {
        headersEncrypted = false;
        var list = new List<ArchiveEntry>();
        var head = new byte[7];
        while (list.Count < maxEntries && ReadExact(s, head))
        {
            var type = head[2];
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(3));
            var size = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(5));
            if (size < 7)
            {
                break;
            }

            var rest = new byte[size - 7];
            if (!ReadExact(s, rest))
            {
                break;
            }

            long addSize = 0;
            if (type == 0x73 && (flags & 0x0080) != 0)
            {
                headersEncrypted = true;
                break;
            }

            if ((flags & 0x8000) != 0 && rest.Length >= 4)
            {
                addSize = BinaryPrimitives.ReadUInt32LittleEndian(rest);
            }

            if (type == 0x74 && rest.Length >= 25)
            {
                var unpacked = (long)BinaryPrimitives.ReadUInt32LittleEndian(rest.AsSpan(4));
                var nameSize = BinaryPrimitives.ReadUInt16LittleEndian(rest.AsSpan(19));
                var nameOffset = 25 + ((flags & 0x100) != 0 ? 8 : 0);
                if ((flags & 0x100) != 0 && rest.Length >= 33) // a header that ends before its high sizes (BUG-434)
                {
                    unpacked |= (long)BinaryPrimitives.ReadUInt32LittleEndian(rest.AsSpan(29)) << 32;
                }

                if (nameOffset + nameSize <= rest.Length)
                {
                    var nameBytes = rest.AsSpan(nameOffset, nameSize);
                    var zero = nameBytes.IndexOf((byte)0);
                    var name = Encoding.UTF8.GetString(zero >= 0 ? nameBytes[..zero] : nameBytes); // Unicode names keep a plain part before NUL
                    list.Add(new ArchiveEntry(name.Replace('\\', '/'), unpacked, (flags & 0x04) != 0));
                    if (zero >= 0 && Rar4UnicodeName(nameBytes[..zero], nameBytes[(zero + 1)..]) is { } unicode && Path.GetExtension(unicode) != Path.GetExtension(name))
                    {
                        // The name the file gets; the plain one is only for old programs and may say anything (BUG-435).
                        list.Add(new ArchiveEntry(unicode.Replace('\\', '/'), unpacked, (flags & 0x04) != 0));
                    }
                }
            }

            Skip(s, addSize);
        }

        return list;
    }

    /// <summary>RAR 4 packs a Unicode name as differences to the plain one: two bits per step say how the next characters are given.</summary>
    private static string? Rar4UnicodeName(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> packed)
    {
        if (packed.Length < 2)
        {
            return null;
        }

        var name = new StringBuilder();
        var high = packed[0] << 8;
        var (p, flags, bits) = (1, 0, 0);
        while (p < packed.Length && name.Length < 4096)
        {
            if (bits == 0)
            {
                (flags, bits) = (packed[p++], 8);
                if (p >= packed.Length)
                {
                    break;
                }
            }

            switch ((flags >> 6) & 3)
            {
                case 0:
                    name.Append((char)packed[p++]);
                    break;
                case 1:
                    name.Append((char)(packed[p++] | high));
                    break;
                case 2:
                    name.Append((char)(packed[p] | (p + 1 < packed.Length ? packed[p + 1] << 8 : 0)));
                    p += 2;
                    break;
                default:
                    int run = packed[p++];
                    var changed = (run & 0x80) != 0;
                    var add = changed && p < packed.Length ? packed[p++] : 0;
                    for (var left = (run & 0x7F) + 2; left > 0 && name.Length < plain.Length; left--)
                    {
                        int c = plain[name.Length];
                        name.Append((char)(changed ? ((c + add) & 0xFF) | high : c));
                    }

                    break;
            }

            flags <<= 2;
            bits -= 2;
        }

        return name.Length == 0 ? null : name.ToString();
    }

    private static List<ArchiveEntry> Rar5(Stream s, int maxEntries, out bool headersEncrypted)
    {
        headersEncrypted = false;
        var list = new List<ArchiveEntry>();
        var crc = new byte[4];
        while (list.Count < maxEntries && ReadExact(s, crc))
        {
            var headerSize = ReadVint(s);
            if (headerSize is null or 0 or > 2 * 1024 * 1024)
            {
                break;
            }

            var header = new byte[headerSize.Value];
            if (!ReadExact(s, header))
            {
                break;
            }

            var p = 0;
            var type = Vint(header, ref p);
            var flags = Vint(header, ref p);
            ulong extraSize = (flags & 0x01) != 0 ? Vint(header, ref p) : 0;
            ulong dataSize = (flags & 0x02) != 0 ? Vint(header, ref p) : 0;
            if (type == 4)
            {
                headersEncrypted = true; // archive encryption header: everything after is encrypted
                break;
            }

            if (type == 2)
            {
                var fileFlags = Vint(header, ref p);
                var unpacked = Vint(header, ref p);
                Vint(header, ref p); // attributes
                if ((fileFlags & 0x02) != 0)
                {
                    p += 4; // mtime
                }

                if ((fileFlags & 0x04) != 0)
                {
                    p += 4; // data CRC32
                }

                Vint(header, ref p); // compression info
                Vint(header, ref p); // host OS
                var nameLenRaw = Vint(header, ref p);
                if (p > header.Length || nameLenRaw > (ulong)(header.Length - p))
                {
                    break; // name length beyond the header: corrupt or hostile
                }

                var nameLen = (int)nameLenRaw;

                var name = Encoding.UTF8.GetString(header, p, nameLen);
                p += nameLen;
                var encrypted = false;
                var extraEnd = (int)Math.Min((ulong)header.Length, (ulong)p + extraSize);
                while (extraSize > 0 && p < extraEnd)
                {
                    var recSize = Vint(header, ref p);
                    var recStart = p;
                    var recType = Vint(header, ref p);
                    if (recType == 0x01)
                    {
                        encrypted = true;
                    }

                    p = (int)Math.Min((ulong)extraEnd, (ulong)recStart + recSize);
                }

                list.Add(new ArchiveEntry(name, (long)Math.Min(unpacked, long.MaxValue), encrypted));
            }

            Skip(s, (long)Math.Min(dataSize, long.MaxValue));
            if (type == 5)
            {
                break; // end of archive
            }
        }

        return list;
    }

    private static ulong? ReadVint(Stream s)
    {
        ulong v = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = s.ReadByte();
            if (b < 0)
            {
                return null;
            }

            v |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return v;
            }
        }

        return null;
    }

    private static ulong Vint(byte[] b, ref int p)
    {
        ulong v = 0;
        for (var shift = 0; shift < 64 && p < b.Length; shift += 7)
        {
            var x = b[p++];
            v |= (ulong)(x & 0x7F) << shift;
            if ((x & 0x80) == 0)
            {
                break;
            }
        }

        return v;
    }

    private static bool ReadExact(Stream s, byte[] buf)
    {
        var read = 0;
        while (read < buf.Length)
        {
            var n = s.Read(buf, read, buf.Length - read);
            if (n == 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }

    /// <summary>
    /// 7z: the directory is in the "next header". 7-Zip compresses it with LZMA by default (kEncodedHeader): one folder of one
    /// LZMA or LZMA2 coder is decoded here (<see cref="Lzma"/>); an encrypted directory (7z -mhe) or another coder returns false.
    /// From the plain header (kHeader) the names are read from the FilesInfo kName property.
    /// </summary>
    public static bool SevenZip(Stream s, out List<ArchiveEntry> entries)
    {
        entries = [];
        var start = new byte[32];
        if (!ReadExact(s, start))
        {
            return false;
        }

        var offset = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(12));
        var size = BinaryPrimitives.ReadInt64LittleEndian(start.AsSpan(20));
        if (offset < 0 || size is <= 0 or > 16 * 1024 * 1024 || !s.CanSeek || offset > s.Length - 32 - size) // no sum that could overflow (BUG-599)
        {
            return false;
        }

        s.Position = 32 + offset;
        var header = new byte[size];
        if (!ReadExact(s, header))
        {
            return false;
        }

        if (header[0] == 0x17)
        {
            try
            {
                header = SevenZipDecodeHeader(s, header);
            }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException)
            {
                return false; // the encoded header's description ends early
            }
        }

        if (header is not { Length: > 0 } || header[0] != 0x01)
        {
            return false;
        }

        // kName (0x11) properties; names are NUL-terminated UTF-16LE. The byte 0x11 may stand elsewhere too (a checksum, or put there
        // to be found first): everything that reads as names is taken, not only the first (BUG-435), within a budget of work.
        var budget = 8L * header.Length;
        for (var i = 1; i < header.Length - 2; i++)
        {
            if (header[i] != 0x11)
            {
                continue;
            }

            var p = i + 1;
            // A size of at least the "external" byte and within the header (BUG-147: 0 or a huge size cast to a negative length).
            if (SevenZipNumber(header, ref p) is not { } len || len == 0 || p >= header.Length || len > (ulong)(header.Length - p) || header[p] != 0)
            {
                continue;
            }

            var data = header.AsSpan(p + 1, (int)len - 1);
            if (data.Length < 4 || data.Length % 2 != 0 || data[^1] != 0 || data[^2] != 0)
            {
                continue; // whole characters, the last name ended
            }

            if ((budget -= data.Length) < 0 || entries.Count >= MaxEntries)
            {
                return false;
            }

            entries.AddRange(Encoding.Unicode.GetString(data).Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(n => new ArchiveEntry(n.Replace('\\', '/'), 0, false)));
        }

        return entries.Count > 0;
    }

    /// <summary>
    /// kEncodedHeader (7zFormat.txt): StreamsInfo with one pack stream and one folder of one coder, LZMA (03 01 01) or LZMA2 (21);
    /// the packed directory is read from the archive and decoded. Null for anything else (AES 06 F1 07 01, filters, several coders).
    /// </summary>
    private static byte[]? SevenZipDecodeHeader(Stream s, byte[] h)
    {
        const long limit = 16 * 1024 * 1024;
        var p = 1;
        ulong? Number() => SevenZipNumber(h, ref p);
        if (h[p++] != 0x06 || Number() is not { } packPos || Number() != 1)
        {
            return null; // PackInfo with one pack stream
        }

        ulong? packSize = null;
        for (var id = h[p++]; id != 0x00; id = h[p++])
        {
            if (id == 0x09)
            {
                packSize = Number();
            }
            else if (id == 0x0A)
            {
                SkipDigests(h, ref p, 1);
            }
            else
            {
                return null;
            }
        }

        if (h[p++] != 0x07 || h[p++] != 0x0B || Number() != 1 || h[p++] != 0x00 || Number() != 1)
        {
            return null; // UnpackInfo, one folder, not external, one coder
        }

        var flags = h[p++];
        if ((flags & 0x90) != 0)
        {
            return null; // complex coder or alternative methods: not for a directory
        }

        var codec = h.AsSpan(p, flags & 0x0F).ToArray();
        p += codec.Length;
        byte[] properties = [];
        if ((flags & 0x20) != 0 && Number() is { } n && n <= 64)
        {
            properties = h.AsSpan(p, (int)n).ToArray();
            p += (int)n;
        }
        else if ((flags & 0x20) != 0)
        {
            return null;
        }

        if (h[p++] != 0x0C || Number() is not { } unpackSize || packSize is not { } packed
            || unpackSize is 0 or > limit || packed is 0 or > limit || 32 + packPos + packed > (ulong)s.Length)
        {
            return null;
        }

        s.Position = 32 + (long)packPos;
        var data = new byte[packed];
        if (!ReadExact(s, data))
        {
            return null;
        }

        return codec switch
        {
            [0x03, 0x01, 0x01] => Lzma.Decode(data, properties, (int)unpackSize),
            [0x21] => Lzma.DecodeLzma2(data, (int)unpackSize),
            _ => null,
        };
    }

    /// <summary>Digests (7zFormat.txt): AllAreDefined, else a bit vector, then a CRC32 per defined item.</summary>
    private static void SkipDigests(byte[] h, ref int p, int items)
    {
        var defined = items;
        if (h[p++] == 0)
        {
            defined = 0;
            for (var i = 0; i < items; i++)
            {
                defined += (h[p + i / 8] >> (7 - i % 8)) & 1;
            }

            p += (items + 7) / 8;
        }

        p += 4 * defined;
    }

    private static ulong? SevenZipNumber(byte[] b, ref int p)
    {
        if (p >= b.Length)
        {
            return null;
        }

        var first = b[p++];
        var mask = 0x80;
        ulong value = 0;
        for (var i = 0; i < 8; i++)
        {
            if ((first & mask) == 0)
            {
                var high = (ulong)(first & (mask - 1));
                return value | (high << (8 * i));
            }

            if (p >= b.Length)
            {
                return null;
            }

            value |= (ulong)b[p++] << (8 * i);
            mask >>= 1;
        }

        return value;
    }
}
