using System.Buffers.Binary;
using System.Text;

namespace BlueMail.Scanner;

/// <summary>
/// OLE2 / Compound File Binary (MS-CFB) reader (layer 4): what the directory names (VBA projects, MSI installers, OLE packages)
/// and the two streams whose macros no name shows: Excel 4.0 macro sheets and PowerPoint's project (BUG-441). Read from the file
/// sector by sector, through every FAT sector: only the first 109 were followed, and a directory beyond 7 MB was not seen.
/// </summary>
internal sealed class CompoundFile
{
    private const uint EndOfChain = 0xFFFFFFFA; // this and above are marks, not sectors
    private static readonly Guid MsiClsid = new("000C1084-0000-0000-C000-000000000046");

    private readonly Stream _s;
    private readonly int _sectorSize;
    private readonly long _sectors;
    private readonly List<uint> _fat = [];
    private readonly uint _firstMiniFat;
    private (uint Start, long Size)? _root;

    public bool IsMsi { get; private set; }
    public bool HasMacros { get; private set; }
    public bool HasEmbeddedPackage { get; private set; }

    /// <summary>A workbook encrypted in its own format: its sheets cannot be looked at.</summary>
    public bool Encrypted { get; private set; }

    public static CompoundFile? Read(Stream s)
    {
        var header = new byte[512];
        s.Position = 0;
        if (s.ReadAtLeast(header, 512, throwOnEndOfStream: false) < 512
            || !header.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1])
            || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x1E)) is not (9 or 12))
        {
            return null;
        }

        return new CompoundFile(s, header);
    }

    private CompoundFile(Stream s, byte[] header)
    {
        _s = s;
        _sectorSize = 1 << BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x1E));
        _sectors = s.Length / _sectorSize + 1;
        _firstMiniFat = U32(header, 0x3C);
        ReadFat(header);
        ReadDirectory(U32(header, 0x30));
    }

    private static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));

    /// <summary>One sector, zeros where the file ends inside it; false beyond the end.</summary>
    private bool Sector(uint n, byte[] into)
    {
        var at = (n + 1L) * _sectorSize;
        if (at >= _s.Length)
        {
            return false;
        }

        _s.Position = at;
        var got = _s.ReadAtLeast(into, _sectorSize, throwOnEndOfStream: false);
        into.AsSpan(got).Clear();
        return true;
    }

    private void ReadFat(byte[] header)
    {
        var count = Math.Min(U32(header, 0x2C), _sectors);
        var sector = new byte[_sectorSize];
        void Add(uint n)
        {
            var there = n < EndOfChain && Sector(n, sector);
            for (var i = 0; i < _sectorSize; i += 4)
            {
                _fat.Add(there ? U32(sector, i) : 0xFFFFFFFF); // a missing sector keeps its place
            }
        }

        var read = 0L;
        for (; read < Math.Min(count, 109); read++)
        {
            Add(U32(header, 0x4C + (int)(read * 4)));
        }

        var difat = new byte[_sectorSize];
        var next = U32(header, 0x44);
        for (var guard = 0L; read < count && next < EndOfChain && guard < _sectors && Sector(next, difat); guard++)
        {
            for (var i = 0; i < _sectorSize - 4 && read < count; i += 4, read++)
            {
                Add(U32(difat, i));
            }

            next = U32(difat, _sectorSize - 4);
        }
    }

    /// <summary>The sectors of a chain; a loop ends after as many as the file has.</summary>
    private IEnumerable<uint> Chain(uint first)
    {
        var n = first;
        for (var guard = 0L; n < EndOfChain && guard < _sectors; guard++)
        {
            yield return n;
            n = n < _fat.Count ? _fat[(int)n] : 0xFFFFFFFE;
        }
    }

    private void ReadDirectory(uint first)
    {
        var sector = new byte[_sectorSize];
        var streams = new List<(string Name, uint Start, long Size)>();
        foreach (var n in Chain(first))
        {
            if (!Sector(n, sector))
            {
                break;
            }

            for (var e = 0; e < _sectorSize; e += 128)
            {
                var entry = sector.AsSpan(e, 128);
                var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x40..]);
                var type = entry[0x42];
                if (type == 0 || nameLen is < 2 or > 64)
                {
                    continue;
                }

                var name = Encoding.Unicode.GetString(entry[..(nameLen - 2)]);
                var at = (Name: name.ToUpperInvariant(), Start: BinaryPrimitives.ReadUInt32LittleEndian(entry[0x74..]),
                    Size: (long)BinaryPrimitives.ReadUInt32LittleEndian(entry[0x78..]));
                HasMacros |= at.Name is "VBA" or "_VBA_PROJECT" or "_VBA_PROJECT_CUR" or "MACROS" or "VBA_PROJECT";
                HasEmbeddedPackage |= name.EndsWith("Ole10Native", StringComparison.Ordinal);
                if (type == 5)
                {
                    IsMsi |= new Guid(entry.Slice(0x50, 16)) == MsiClsid;
                    _root ??= (at.Start, at.Size);
                }
                else if (at.Name is "WORKBOOK" or "BOOK" or "POWERPOINT DOCUMENT" && streams.Count < 16)
                {
                    streams.Add(at);
                }
            }
        }

        foreach (var (name, start, size) in streams.Where(_ => !HasMacros))
        {
            if (name == "POWERPOINT DOCUMENT")
            {
                HasMacros |= HasPowerPointProject(Blocks(start, size));
            }
            else
            {
                ReadWorkbook(Blocks(start, size));
            }
        }
    }

    /// <summary>The bytes of a stream, sector by sector; a small one lies in the root's stream of 64-byte sectors.</summary>
    private IEnumerable<ReadOnlyMemory<byte>> Blocks(uint start, long size)
    {
        var sector = new byte[_sectorSize];
        if (size >= 4096 || _root is not { } root)
        {
            foreach (var n in Chain(start))
            {
                if (size <= 0 || !Sector(n, sector))
                {
                    yield break;
                }

                yield return sector.AsMemory(0, (int)Math.Min(size, _sectorSize));
                size -= _sectorSize;
            }

            yield break;
        }

        var container = Chain(root.Start).ToList();
        var miniFat = Chain(_firstMiniFat).ToList();
        var entries = _sectorSize / 4;
        for (var mini = start; size > 0 && mini < EndOfChain; size -= 64)
        {
            var at = mini * 64L;
            if (at / _sectorSize >= container.Count || !Sector(container[(int)(at / _sectorSize)], sector))
            {
                yield break;
            }

            yield return sector.AsMemory((int)(at % _sectorSize), (int)Math.Min(size, 64));
            if (mini / entries >= miniFat.Count || !Sector(miniFat[(int)(mini / entries)], sector))
            {
                yield break;
            }

            mini = U32(sector, (int)(mini % entries) * 4);
        }
    }

    /// <summary>The records before the first sheet (MS-XLS): BoundSheet8 says of every sheet what it is, 1 = Excel 4.0 macros.</summary>
    private void ReadWorkbook(IEnumerable<ReadOnlyMemory<byte>> blocks)
    {
        var record = new byte[4 + 6];
        var have = 0;
        var skip = 0L;
        foreach (var block in blocks)
        {
            foreach (var b in block.ToArray())
            {
                if (skip > 0)
                {
                    skip--;
                    continue;
                }

                record[have++] = b;
                if (have < 4)
                {
                    continue;
                }

                var type = BinaryPrimitives.ReadUInt16LittleEndian(record);
                var length = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(2));
                switch (type)
                {
                    case 0x0A: // EOF of the globals
                        return;
                    case 0x2F: // FilePass
                        Encrypted = true;
                        return;
                    case 0x85 when length >= 6:
                        if (have < 10)
                        {
                            continue;
                        }

                        if (record[9] == 1)
                        {
                            HasMacros = true;
                            return;
                        }

                        length -= 6;
                        break;
                }

                skip = length;
                have = 0;
            }
        }
    }

    /// <summary>VbaInfoAtom (MS-PPT 2.4.11): its header, then a reference, fHasMacros = 1 and the version 2.</summary>
    private static bool HasPowerPointProject(IEnumerable<ReadOnlyMemory<byte>> blocks)
    {
        const int atom = 20;
        var window = new byte[atom - 1 + 4096];
        var kept = 0;
        foreach (var block in blocks)
        {
            block.Span.CopyTo(window.AsSpan(kept));
            var text = window.AsSpan(0, kept + block.Length);
            for (var from = 0; text[from..].IndexOf((ReadOnlySpan<byte>)[0x02, 0x00, 0x00, 0x04, 0x0C, 0x00, 0x00, 0x00]) is >= 0 and var at; from += at + 1)
            {
                if (from + at + atom <= text.Length && text.Slice(from + at + 12, 8).SequenceEqual((ReadOnlySpan<byte>)[1, 0, 0, 0, 2, 0, 0, 0]))
                {
                    return true;
                }
            }

            var keep = Math.Min(text.Length, atom - 1);
            text[^keep..].CopyTo(window);
            kept = keep;
        }

        return false;
    }
}
