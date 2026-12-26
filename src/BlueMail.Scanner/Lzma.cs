using System.Buffers.Binary;

namespace BlueMail.Scanner;

/// <summary>
/// LZMA and LZMA2 decoding (the algorithm of Igor Pavlov's LZMA specification, LzmaSpec.cpp, and the LZMA2 chunk format of
/// xz/7-Zip), for what the scanner must read inside archives: 7z directories compressed with LZMA (kEncodedHeader). The whole
/// output is one buffer of a known, bounded size, which is also the dictionary. Damaged input gives null, never an exception.
/// </summary>
public static class Lzma
{
    /// <summary>Raw LZMA (no header) with the 7z coder properties (lc/lp/pb byte + dictionary size), to exactly <paramref name="size"/> bytes.</summary>
    public static byte[]? Decode(ReadOnlySpan<byte> input, ReadOnlySpan<byte> properties, int size)
    {
        if (properties.Length < 5 || size < 0)
        {
            return null;
        }

        var decoder = new Decoder(size);
        try
        {
            return decoder.SetProperties(properties[0]) && decoder.Chunk(input, size, allowEndMarker: true) && decoder.Position == size ? decoder.Output : null;
        }
        catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>LZMA2 (chunks of LZMA or stored data) to exactly <paramref name="size"/> bytes.</summary>
    public static byte[]? DecodeLzma2(ReadOnlySpan<byte> input, int size)
    {
        if (size < 0)
        {
            return null;
        }

        var decoder = new Decoder(size);
        var p = 0;
        var needProperties = true;
        try
        {
            while (true)
            {
                if (p >= input.Length)
                {
                    return null;
                }

                var control = input[p++];
                if (control == 0x00)
                {
                    return decoder.Position == size ? decoder.Output : null;
                }

                if (control is 0x01 or 0x02)
                {
                    // Stored chunk (0x01 also resets the dictionary).
                    if (p + 2 > input.Length)
                    {
                        return null;
                    }

                    var stored = BinaryPrimitives.ReadUInt16BigEndian(input[p..]) + 1;
                    p += 2;
                    if (control == 0x01)
                    {
                        decoder.ResetDictionary();
                    }

                    if (p + stored > input.Length || !decoder.Copy(input.Slice(p, stored)))
                    {
                        return null;
                    }

                    p += stored;
                    continue;
                }

                if (control < 0x80 || p + 4 > input.Length)
                {
                    return null;
                }

                var unpacked = ((control & 0x1F) << 16) + BinaryPrimitives.ReadUInt16BigEndian(input[p..]) + 1;
                var packed = BinaryPrimitives.ReadUInt16BigEndian(input[(p + 2)..]) + 1;
                p += 4;
                var reset = (control >> 5) & 3;
                if (reset >= 2)
                {
                    // lc + lp is at most 4 in LZMA2 (xz lzma2_decoder.c): more makes tables of megabytes for each chunk of a few bytes (BUG-598).
                    if (p >= input.Length || (input[p] % 9) + (input[p] / 9 % 5) > 4 || !decoder.SetProperties(input[p++]))
                    {
                        return null;
                    }

                    needProperties = false;
                }
                else if (needProperties)
                {
                    return null;
                }

                if (reset == 3)
                {
                    decoder.ResetDictionary();
                }

                if (reset >= 1)
                {
                    decoder.ResetState();
                }

                if (p + packed > input.Length || !decoder.Chunk(input.Slice(p, packed), unpacked, allowEndMarker: false))
                {
                    return null;
                }

                p += packed;
            }
        }
        catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private const int NumStates = 12;
    private const int PosBitsMax = 4;
    private const int LenToPosStates = 4;
    private const int EndPosModelIndex = 14;
    private const int FullDistances = 128;
    private const int AlignBits = 4;
    private const int MatchMinLen = 2;
    private const ushort ProbInit = 1024;

    private sealed class Decoder(int size)
    {
        public byte[] Output { get; } = new byte[size];
        public int Position { get; private set; }

        private int _start; // of the current dictionary: positions and the byte before count from here
        private int _lc, _lp, _pb;
        private ushort[] _literals = [];
        private readonly ushort[] _isMatch = new ushort[NumStates << PosBitsMax];
        private readonly ushort[] _isRep = new ushort[NumStates];
        private readonly ushort[] _isRepG0 = new ushort[NumStates];
        private readonly ushort[] _isRepG1 = new ushort[NumStates];
        private readonly ushort[] _isRepG2 = new ushort[NumStates];
        private readonly ushort[] _isRep0Long = new ushort[NumStates << PosBitsMax];
        private readonly ushort[][] _posSlot = [new ushort[1 << 6], new ushort[1 << 6], new ushort[1 << 6], new ushort[1 << 6]];
        private readonly ushort[] _posDecoders = new ushort[1 + FullDistances - EndPosModelIndex];
        private readonly ushort[] _align = new ushort[1 << AlignBits];
        private readonly LenDecoder _len = new();
        private readonly LenDecoder _repLen = new();
        private int _state;
        private uint _rep0, _rep1, _rep2, _rep3;

        public void ResetDictionary() => _start = Position;

        public bool SetProperties(byte d)
        {
            if (d >= 9 * 5 * 5)
            {
                return false;
            }

            _lc = d % 9;
            d /= 9;
            _lp = d % 5;
            _pb = d / 5;
            _literals = new ushort[0x300 << (_lc + _lp)];
            ResetState();
            return true;
        }

        public void ResetState()
        {
            Array.Fill(_literals, ProbInit);
            foreach (var a in new[] { _isMatch, _isRep, _isRepG0, _isRepG1, _isRepG2, _isRep0Long, _posDecoders, _align })
            {
                Array.Fill(a, ProbInit);
            }

            foreach (var a in _posSlot)
            {
                Array.Fill(a, ProbInit);
            }

            _len.Reset();
            _repLen.Reset();
            _state = 0;
            _rep0 = _rep1 = _rep2 = _rep3 = 0;
        }

        public bool Copy(ReadOnlySpan<byte> data)
        {
            if (Position + data.Length > Output.Length)
            {
                return false;
            }

            data.CopyTo(Output.AsSpan(Position));
            Position += data.Length;
            return true;
        }

        private byte Back(uint distance) => Output[Position - (int)distance];

        private void Put(byte b) => Output[Position++] = b;

        /// <summary>Decodes <paramref name="count"/> bytes from one range-coded chunk.</summary>
        public bool Chunk(ReadOnlySpan<byte> input, int count, bool allowEndMarker)
        {
            if (_literals.Length == 0 || Position + count > Output.Length)
            {
                return false;
            }

            var rc = new RangeDecoder(input);
            var end = Position + count;
            var pbMask = (1 << _pb) - 1;
            var lpMask = (1 << _lp) - 1;
            while (Position < end)
            {
                var posState = (Position - _start) & pbMask;
                if (rc.Bit(ref _isMatch[(_state << PosBitsMax) + posState]) == 0)
                {
                    var prev = Position > _start ? Output[Position - 1] : 0;
                    var offset = 0x300 * ((((Position - _start) & lpMask) << _lc) + (prev >> (8 - _lc)));
                    var symbol = 1;
                    if (_state >= 7)
                    {
                        if (_rep0 + 1 > Position)
                        {
                            return false;
                        }

                        int matchByte = Back(_rep0 + 1);
                        do
                        {
                            var matchBit = (matchByte >> 7) & 1;
                            matchByte <<= 1;
                            var bit = rc.Bit(ref _literals[offset + ((1 + matchBit) << 8) + symbol]);
                            symbol = (symbol << 1) | bit;
                            if (matchBit != bit)
                            {
                                break;
                            }
                        }
                        while (symbol < 0x100);
                    }

                    while (symbol < 0x100)
                    {
                        symbol = (symbol << 1) | rc.Bit(ref _literals[offset + symbol]);
                    }

                    Put((byte)(symbol - 0x100));
                    _state = _state < 4 ? 0 : _state < 10 ? _state - 3 : _state - 6;
                    continue;
                }

                int len;
                if (rc.Bit(ref _isRep[_state]) != 0)
                {
                    if (Position == 0)
                    {
                        return false;
                    }

                    if (rc.Bit(ref _isRepG0[_state]) == 0)
                    {
                        if (rc.Bit(ref _isRep0Long[(_state << PosBitsMax) + posState]) == 0)
                        {
                            if (_rep0 + 1 > Position)
                            {
                                return false;
                            }

                            _state = _state < 7 ? 9 : 11;
                            Put(Back(_rep0 + 1));
                            continue;
                        }
                    }
                    else
                    {
                        uint dist;
                        if (rc.Bit(ref _isRepG1[_state]) == 0)
                        {
                            dist = _rep1;
                        }
                        else
                        {
                            if (rc.Bit(ref _isRepG2[_state]) == 0)
                            {
                                dist = _rep2;
                            }
                            else
                            {
                                dist = _rep3;
                                _rep3 = _rep2;
                            }

                            _rep2 = _rep1;
                        }

                        _rep1 = _rep0;
                        _rep0 = dist;
                    }

                    len = _repLen.Decode(ref rc, posState);
                    _state = _state < 7 ? 8 : 11;
                }
                else
                {
                    _rep3 = _rep2;
                    _rep2 = _rep1;
                    _rep1 = _rep0;
                    len = _len.Decode(ref rc, posState);
                    _state = _state < 7 ? 7 : 10;
                    _rep0 = Distance(ref rc, len);
                    if (_rep0 == 0xFFFFFFFF)
                    {
                        return allowEndMarker && Position == end; // the end marker: only where the output is complete
                    }
                }

                len += MatchMinLen;
                if (_rep0 + 1 > Position || Position + len > end)
                {
                    return false;
                }

                for (var i = 0; i < len; i++)
                {
                    Put(Back(_rep0 + 1));
                }
            }

            return true;
        }

        private uint Distance(ref RangeDecoder rc, int len)
        {
            var lenState = Math.Min(len, LenToPosStates - 1);
            var slot = rc.Tree(_posSlot[lenState], 6);
            if (slot < 4)
            {
                return (uint)slot;
            }

            var directBits = (slot >> 1) - 1;
            var dist = (uint)((2 | (slot & 1)) << directBits);
            if (slot < EndPosModelIndex)
            {
                return dist + (uint)rc.ReverseTree(_posDecoders, (int)dist - slot, directBits);
            }

            dist += rc.Direct(directBits - AlignBits) << AlignBits;
            return dist + (uint)rc.ReverseTree(_align, 0, AlignBits);
        }
    }

    private sealed class LenDecoder
    {
        private ushort _choice, _choice2;
        private readonly ushort[][] _low = Enumerable.Range(0, 1 << PosBitsMax).Select(_ => new ushort[1 << 3]).ToArray();
        private readonly ushort[][] _mid = Enumerable.Range(0, 1 << PosBitsMax).Select(_ => new ushort[1 << 3]).ToArray();
        private readonly ushort[] _high = new ushort[1 << 8];

        public void Reset()
        {
            _choice = _choice2 = ProbInit;
            foreach (var a in _low.Concat(_mid))
            {
                Array.Fill(a, ProbInit);
            }

            Array.Fill(_high, ProbInit);
        }

        public int Decode(ref RangeDecoder rc, int posState)
        {
            if (rc.Bit(ref _choice) == 0)
            {
                return rc.Tree(_low[posState], 3);
            }

            return rc.Bit(ref _choice2) == 0 ? 8 + rc.Tree(_mid[posState], 3) : 16 + rc.Tree(_high, 8);
        }
    }

    private ref struct RangeDecoder
    {
        private readonly ReadOnlySpan<byte> _input;
        private int _p;
        private uint _range;
        private uint _code;

        public RangeDecoder(ReadOnlySpan<byte> input)
        {
            if (input.Length < 5 || input[0] != 0)
            {
                throw new InvalidDataException("Bad range coder start.");
            }

            _input = input;
            _code = BinaryPrimitives.ReadUInt32BigEndian(input[1..]);
            _p = 5;
            _range = 0xFFFFFFFF;
            if (_code == _range)
            {
                throw new InvalidDataException("Bad range coder start.");
            }
        }

        private void Normalize()
        {
            if (_range < 1u << 24)
            {
                if (_p >= _input.Length)
                {
                    throw new InvalidDataException("Input ended.");
                }

                _range <<= 8;
                _code = (_code << 8) | _input[_p++];
            }
        }

        public int Bit(ref ushort prob)
        {
            var bound = (_range >> 11) * prob;
            int bit;
            if (_code < bound)
            {
                prob += (ushort)(((1 << 11) - prob) >> 5);
                _range = bound;
                bit = 0;
            }
            else
            {
                prob -= (ushort)(prob >> 5);
                _code -= bound;
                _range -= bound;
                bit = 1;
            }

            Normalize();
            return bit;
        }

        public uint Direct(int bits)
        {
            uint result = 0;
            for (; bits > 0; bits--)
            {
                _range >>= 1;
                _code -= _range;
                var t = 0 - (_code >> 31);
                _code += _range & t;
                if (_code == _range)
                {
                    throw new InvalidDataException("Corrupted direct bits.");
                }

                Normalize();
                result = (result << 1) + t + 1;
            }

            return result;
        }

        public int Tree(ushort[] probs, int bits)
        {
            var m = 1;
            for (var i = 0; i < bits; i++)
            {
                m = (m << 1) + Bit(ref probs[m]);
            }

            return m - (1 << bits);
        }

        public int ReverseTree(ushort[] probs, int offset, int bits)
        {
            var m = 1;
            var symbol = 0;
            for (var i = 0; i < bits; i++)
            {
                var bit = Bit(ref probs[offset + m]);
                m = (m << 1) + bit;
                symbol |= bit << i;
            }

            return symbol;
        }
    }
}
