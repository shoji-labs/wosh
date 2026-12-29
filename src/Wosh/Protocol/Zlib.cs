using System.Buffers.Binary;
using System.Numerics;

namespace Wosh.Protocol;

/// <summary>The numbers RFC 1950 (zlib) and RFC 1951 (deflate) give.</summary>
internal static class Deflate
{
    public const int HeaderBytes = 2, ChecksumBytes = 4;
    public const int EndOfBlock = 256;
    public const int FirstLengthSymbol = 257;
    public const int ShortestMatch = 3, LongestMatch = 258, Window = 32768;
    public const int LengthSymbols = 288, DistanceSymbols = 30;
    public const int LongestCode = 15;

    // The shortest length and distance of each symbol, and the extra bits that say how much longer.
    // Arrays: a span of shorts allocates on every use in a debug build.
    public static readonly short[] LengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];

    public static ReadOnlySpan<byte> LengthExtra => [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];

    public static readonly short[] DistanceBase = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];

    public static ReadOnlySpan<byte> DistanceExtra => [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];

    /// <summary>Adler-32, the check at the end of a zlib stream.</summary>
    public static uint Checksum(ReadOnlySpan<byte> bytes)
    {
        const uint modulus = 65521;
        const int mostBeforeOverflow = 5552;
        uint a = 1, b = 0;
        while (!bytes.IsEmpty)
        {
            var run = bytes[..Math.Min(bytes.Length, mostBeforeOverflow)];
            foreach (var value in run)
            {
                a += value;
                b += a;
            }

            (a, b) = (a % modulus, b % modulus);
            bytes = bytes[run.Length..];
        }

        return (b << 16) | a;
    }
}

/// <summary>
/// Compresses into a zlib stream, in one block with deflate's fixed codes.
/// .NET's ZLibStream packs a little tighter, but allocates for every use.
/// </summary>
internal sealed class ZlibCompressor
{
    private const int HashBits = 12;
    private const int NoPosition = -1;

    private readonly int[] _lastSeen = new int[1 << HashBits];
    private ReusableBuffer _output = null!;
    private ulong _bits;
    private int _bitCount;

    /// <summary>Adds <paramref name="input"/>, compressed, to <paramref name="output"/>.</summary>
    public void Compress(ReadOnlySpan<byte> input, ReusableBuffer output)
    {
        (_output, _bits, _bitCount) = (output, 0, 0);
        output.Add([0x78, 0x01]); // deflate, a 32K window, the fastest level
        const uint lastBlock = 1, fixedCodes = 1;
        Put(lastBlock, 1);
        Put(fixedCodes, 2);

        _lastSeen.AsSpan().Fill(NoPosition);
        for (var at = 0; at < input.Length;)
        {
            var (length, distance) = FindMatch(input, at);
            if (length == 0)
            {
                PutSymbol(input[at++]);
                continue;
            }

            PutMatch(length, distance);
            for (var end = at + length; at < end; at++)
            {
                Remember(input, at);
            }
        }

        PutSymbol(Deflate.EndOfBlock);
        Put(0, (8 - (_bitCount & 7)) & 7);
        Span<byte> checksum = stackalloc byte[Deflate.ChecksumBytes];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, Deflate.Checksum(input));
        output.Add(checksum);
    }

    // The longest text from `at` on that is also at the last place with the same three bytes.
    private (int Length, int Distance) FindMatch(ReadOnlySpan<byte> input, int at)
    {
        var before = Remember(input, at);
        if (before == NoPosition || at - before > Deflate.Window)
        {
            return default;
        }

        var most = Math.Min(Deflate.LongestMatch, input.Length - at);
        var length = input.Slice(at, most).CommonPrefixLength(input.Slice(before, most));
        return length < Deflate.ShortestMatch ? default : (length, at - before);
    }

    // Notes the three bytes at `at`; returns where they, or others with their hash, were last.
    private int Remember(ReadOnlySpan<byte> input, int at)
    {
        if (at + Deflate.ShortestMatch > input.Length)
        {
            return NoPosition;
        }

        const uint spread = 2654435761; // Knuth's multiplicative hash
        var text = (uint)(input[at] | (input[at + 1] << 8) | (input[at + 2] << 16));
        ref var last = ref _lastSeen[(text * spread) >> (32 - HashBits)];
        var before = last;
        last = at;
        return before;
    }

    private void PutMatch(int length, int distance)
    {
        var symbol = SymbolOf(Deflate.LengthBase, length);
        PutSymbol(Deflate.FirstLengthSymbol + symbol);
        Put((uint)(length - Deflate.LengthBase[symbol]), Deflate.LengthExtra[symbol]);

        const int distanceCodeBits = 5;
        symbol = SymbolOf(Deflate.DistanceBase, distance);
        PutCode((uint)symbol, distanceCodeBits);
        Put((uint)(distance - Deflate.DistanceBase[symbol]), Deflate.DistanceExtra[symbol]);
    }

    // The last symbol whose base is not above the value.
    private static int SymbolOf(ReadOnlySpan<short> bases, int value)
    {
        var symbol = bases.Length - 1;
        while (bases[symbol] > value)
        {
            symbol--;
        }

        return symbol;
    }

    // RFC 1951, 3.2.6: the fixed code of each literal and length.
    private void PutSymbol(int symbol)
    {
        switch (symbol)
        {
            case < 144: PutCode((uint)(0x30 + symbol), 8); break;
            case < 256: PutCode((uint)(0x190 + symbol - 144), 9); break;
            case < 280: PutCode((uint)(symbol - 256), 7); break;
            default: PutCode((uint)(0xC0 + symbol - 280), 8); break;
        }
    }

    // Codes go most significant bit first, everything else least.
    private void PutCode(uint code, int length)
    {
        uint reversed = 0;
        for (var i = 0; i < length; i++)
        {
            reversed = (reversed << 1) | ((code >> i) & 1);
        }

        Put(reversed, length);
    }

    private void Put(uint value, int count)
    {
        _bits |= (ulong)value << _bitCount;
        for (_bitCount += count; _bitCount >= 8; _bitCount -= 8)
        {
            _output.Add((byte)_bits);
            _bits >>= 8;
        }
    }
}

/// <summary>Reads a zlib stream, whatever codes it uses. Allocates nothing, where .NET's ZLibStream does for every use.</summary>
internal sealed class ZlibDecompressor
{
    private readonly HuffmanCode _literals = new(Deflate.LengthSymbols);
    private readonly HuffmanCode _distances = new(Deflate.DistanceSymbols + 2); // the fixed code has two more, never used
    private readonly HuffmanCode _lengths = new(CodeLengthOrder.Length);

    // The code lengths' own order (RFC 1951, 3.2.7).
    private static ReadOnlySpan<byte> CodeLengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    /// <summary>Adds what <paramref name="stream"/> holds to <paramref name="output"/>. False when it is malformed or holds more than <paramref name="limit"/> bytes.</summary>
    public bool TryDecompress(ReadOnlySpan<byte> stream, ReusableBuffer output, int limit)
    {
        const int deflateMethod = 8, dictionaryFlag = 0x20, headerCheck = 31;
        if (stream.Length < Deflate.HeaderBytes + Deflate.ChecksumBytes
            || (stream[0] & 0xf) != deflateMethod
            || (stream[1] & dictionaryFlag) != 0
            || BinaryPrimitives.ReadUInt16BigEndian(stream) % headerCheck != 0)
        {
            return false;
        }

        var start = output.Length;
        var bits = new BitReader(stream[Deflate.HeaderBytes..^Deflate.ChecksumBytes]);
        bool isLast;
        do
        {
            isLast = bits.Take(1) == 1;
            var isRead = bits.Take(2) switch
            {
                0 => ReadStored(ref bits, output, start + limit),
                1 => UseFixedCodes() && ReadCoded(ref bits, output, start, limit),
                2 => ReadCodes(ref bits) && ReadCoded(ref bits, output, start, limit),
                _ => false,
            };
            if (!isRead || bits.IsPastEnd)
            {
                return false;
            }
        }
        while (!isLast);

        return Deflate.Checksum(output.Written[start..]) == BinaryPrimitives.ReadUInt32BigEndian(stream[^Deflate.ChecksumBytes..]);
    }

    private static bool ReadStored(ref BitReader bits, ReusableBuffer output, int limit)
    {
        bits.SkipToByte();
        var length = bits.Take(16);
        if ((bits.Take(16) ^ 0xffff) != length || output.Length + length > limit || !bits.TakeBytes(length, out var bytes))
        {
            return false;
        }

        output.Add(bytes);
        return true;
    }

    private bool ReadCoded(ref BitReader bits, ReusableBuffer output, int start, int limit)
    {
        while (true)
        {
            var symbol = _literals.Read(ref bits);
            if (symbol == Deflate.EndOfBlock)
            {
                return true;
            }

            if (symbol is >= 0 and < Deflate.EndOfBlock)
            {
                if (output.Length - start >= limit)
                {
                    return false;
                }

                output.Add((byte)symbol);
                continue;
            }

            var length = symbol - Deflate.FirstLengthSymbol;
            if (length < 0 || length >= Deflate.LengthBase.Length)
            {
                return false;
            }

            var count = Deflate.LengthBase[length] + bits.Take(Deflate.LengthExtra[length]);
            var distance = _distances.Read(ref bits);
            if (distance is < 0 or >= Deflate.DistanceSymbols)
            {
                return false;
            }

            var back = Deflate.DistanceBase[distance] + bits.Take(Deflate.DistanceExtra[distance]);
            if (bits.IsPastEnd || back > output.Length - start || output.Length - start + count > limit)
            {
                return false;
            }

            output.Repeat(back, count);
        }
    }

    private bool UseFixedCodes()
    {
        Span<byte> lengths = stackalloc byte[Deflate.LengthSymbols];
        lengths[..144].Fill(8);
        lengths[144..256].Fill(9);
        lengths[256..280].Fill(7);
        lengths[280..].Fill(8);
        Span<byte> distances = stackalloc byte[Deflate.DistanceSymbols + 2];
        distances.Fill(5);
        return _literals.Set(lengths) && _distances.Set(distances);
    }

    // RFC 1951, 3.2.7: the codes' lengths come first, themselves coded.
    private bool ReadCodes(ref BitReader bits)
    {
        const int repeatLast = 16, zeros = 17, moreZeros = 18;
        var literals = bits.Take(5) + Deflate.FirstLengthSymbol;
        var distances = bits.Take(5) + 1;
        var given = bits.Take(4) + 4;
        if (literals > Deflate.LengthSymbols || distances > Deflate.DistanceSymbols)
        {
            return false;
        }

        Span<byte> lengths = stackalloc byte[Deflate.LengthSymbols + Deflate.DistanceSymbols];
        lengths.Clear();
        for (var i = 0; i < given; i++)
        {
            lengths[CodeLengthOrder[i]] = (byte)bits.Take(3);
        }

        if (!_lengths.Set(lengths[..CodeLengthOrder.Length]))
        {
            return false;
        }

        lengths.Clear();
        for (var at = 0; at < literals + distances;)
        {
            var symbol = _lengths.Read(ref bits);
            if (symbol < 0 || bits.IsPastEnd || (symbol == repeatLast && at == 0))
            {
                return false;
            }

            if (symbol < repeatLast)
            {
                lengths[at++] = (byte)symbol;
                continue;
            }

            var value = symbol == repeatLast ? lengths[at - 1] : (byte)0;
            var count = symbol switch
            {
                repeatLast => 3 + bits.Take(2),
                zeros => 3 + bits.Take(3),
                moreZeros => 11 + bits.Take(7),
                _ => 0,
            };
            if (count == 0 || at + count > literals + distances)
            {
                return false;
            }

            lengths.Slice(at, count).Fill(value);
            at += count;
        }

        return _literals.Set(lengths[..literals]) && _distances.Set(lengths.Slice(literals, distances));
    }

    /// <summary>Bits, least significant first. Past the end it gives zeros and says so.</summary>
    private ref struct BitReader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _at;

        public readonly bool IsPastEnd => _at > _bytes.Length * 8;

        public int Take(int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++, _at++)
            {
                var index = _at >> 3;
                if (index < _bytes.Length)
                {
                    value |= ((_bytes[index] >> (_at & 7)) & 1) << i;
                }
            }

            return value;
        }

        public void SkipToByte() => _at = (_at + 7) & ~7;

        public bool TakeBytes(int count, out ReadOnlySpan<byte> bytes)
        {
            var index = _at >> 3;
            if (index + count > _bytes.Length)
            {
                bytes = default;
                return false;
            }

            bytes = _bytes.Slice(index, count);
            _at += count * 8;
            return true;
        }
    }

    /// <summary>A canonical Huffman code (RFC 1951, 3.2.2), known by the length of each symbol's code.</summary>
    private sealed class HuffmanCode(int symbols)
    {
        private readonly short[] _ofLength = new short[Deflate.LongestCode + 1]; // how many codes have each length
        private readonly short[] _inOrder = new short[symbols]; // symbols by code

        /// <summary>False when more codes are asked for than there are.</summary>
        public bool Set(ReadOnlySpan<byte> lengths)
        {
            _ofLength.AsSpan().Clear();
            foreach (var length in lengths)
            {
                _ofLength[length]++;
            }

            _ofLength[0] = 0;
            Span<short> next = stackalloc short[Deflate.LongestCode + 1];
            next[0] = 0;
            var free = 1;
            for (var length = 1; length <= Deflate.LongestCode; length++)
            {
                free = (free << 1) - _ofLength[length];
                if (free < 0)
                {
                    return false;
                }

                next[length] = (short)(next[length - 1] + _ofLength[length - 1]);
            }

            for (var symbol = 0; symbol < lengths.Length; symbol++)
            {
                if (lengths[symbol] != 0)
                {
                    _inOrder[next[lengths[symbol]]++] = (short)symbol;
                }
            }

            return true;
        }

        /// <summary>The next symbol, or -1 when the bits are no code.</summary>
        public int Read(ref BitReader bits)
        {
            int code = 0, first = 0, index = 0;
            for (var length = 1; length <= Deflate.LongestCode; length++)
            {
                code |= bits.Take(1);
                int count = _ofLength[length];
                if (code - first < count)
                {
                    return bits.IsPastEnd ? -1 : _inOrder[index + code - first];
                }

                index += count;
                first = (first + count) << 1;
                code <<= 1;
            }

            return -1;
        }
    }
}
