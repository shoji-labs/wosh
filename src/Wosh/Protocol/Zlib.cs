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
    public const int LongestCode = 15, LongestLengthCode = 7;
    public const int FewestLengthCodes = 4;
    public const int RepeatLast = 16, RepeatZero = 17, RepeatZeroLong = 18; // in the codes' lengths
    public const byte FixedDistanceLength = 5;

    // The code lengths' own order (RFC 1951, 3.2.7).
    public static ReadOnlySpan<byte> CodeLengthOrder => [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    // The shortest length and distance of each symbol, and the extra bits that say how much longer.
    // Arrays: a span of shorts allocates on every use in a debug build.
    public static readonly short[] LengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];

    public static ReadOnlySpan<byte> LengthExtra => [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];

    public static readonly short[] DistanceBase = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];

    public static ReadOnlySpan<byte> DistanceExtra => [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];

    /// <summary>RFC 1951, 3.2.6: how long the fixed code of each literal and length is.</summary>
    public static void FixedLiteralLengths(Span<byte> lengths)
    {
        lengths[..144].Fill(8);
        lengths[144..256].Fill(9);
        lengths[256..280].Fill(7);
        lengths[280..].Fill(8);
    }

    public static int RepeatExtraBits(int symbol) => symbol switch
    {
        RepeatLast => 2,
        RepeatZero => 3,
        RepeatZeroLong => 7,
        _ => 0,
    };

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
/// Compresses into a zlib stream of one block, with codes made for its
/// contents or deflate's fixed ones, whichever is shorter. Allocates nothing
/// once its buffers have grown, where .NET's ZLibStream does for every use.
/// </summary>
internal sealed class ZlibCompressor
{
    private const int HashBits = 12;
    private const int NoPosition = -1;

    // Places with the same three bytes to try for a longer match.
    private const int MostTries = 32;

    // A match's length is above its distance in a token; a literal is its byte.
    private const int LengthShift = 16;

    private readonly int[] _lastSeen = new int[1 << HashBits];
    private readonly int[] _seenBefore = new int[Deflate.Window]; // by position modulo the window
    private readonly int[] _literalCounts = new int[Deflate.LengthSymbols];
    private readonly int[] _distanceCounts = new int[Deflate.DistanceSymbols];
    private readonly int[] _lengthCounts = new int[Deflate.CodeLengthOrder.Length];
    private readonly PrefixCode _fixedLiterals = new(Deflate.LengthSymbols);
    private readonly PrefixCode _fixedDistances = new(Deflate.DistanceSymbols);
    private readonly PrefixCode _literals = new(Deflate.LengthSymbols);
    private readonly PrefixCode _distances = new(Deflate.DistanceSymbols);
    private readonly PrefixCode _lengths = new(Deflate.CodeLengthOrder.Length);

    // The two codes' lengths as they are written: a symbol, and above it the value of its extra bits.
    private readonly int[] _header = new int[Deflate.LengthSymbols + Deflate.DistanceSymbols];
    private int _headerLength;
    private uint[] _tokens = [];
    private int _tokenCount;
    private ReusableBuffer _output = null!;
    private ulong _bits;
    private int _bitCount;

    public ZlibCompressor()
    {
        Span<byte> lengths = stackalloc byte[Deflate.LengthSymbols];
        Deflate.FixedLiteralLengths(lengths);
        _fixedLiterals.Set(lengths);
        lengths[..Deflate.DistanceSymbols].Fill(Deflate.FixedDistanceLength);
        _fixedDistances.Set(lengths[..Deflate.DistanceSymbols]);
    }

    /// <summary>Adds <paramref name="input"/>, compressed, to <paramref name="output"/>.</summary>
    public void Compress(ReadOnlySpan<byte> input, ReusableBuffer output)
    {
        (_output, _bits, _bitCount) = (output, 0, 0);
        output.Add([0x78, 0x01]); // deflate, a 32K window
        FindTokens(input);
        MakeCodes();

        const uint lastBlock = 1, fixedCodes = 1, ownCodes = 2;
        Put(lastBlock, 1);
        if (HeaderBits() + BodyBits(_literals, _distances) < BodyBits(_fixedLiterals, _fixedDistances))
        {
            Put(ownCodes, 2);
            PutHeader();
            PutTokens(_literals, _distances);
        }
        else
        {
            Put(fixedCodes, 2);
            PutTokens(_fixedLiterals, _fixedDistances);
        }

        Put(0, (8 - (_bitCount & 7)) & 7);
        Span<byte> checksum = stackalloc byte[Deflate.ChecksumBytes];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, Deflate.Checksum(input));
        output.Add(checksum);
    }

    // --- matches ---------------------------------------------------------

    private void FindTokens(ReadOnlySpan<byte> input)
    {
        if (_tokens.Length < input.Length)
        {
            _tokens = new uint[Math.Max(input.Length, 2 * _tokens.Length)];
        }

        _tokenCount = 0;
        _literalCounts.AsSpan().Clear();
        _distanceCounts.AsSpan().Clear();
        _literalCounts[Deflate.EndOfBlock] = 1;
        _lastSeen.AsSpan().Fill(NoPosition);

        var match = FindMatch(input, 0);
        for (var at = 0; at < input.Length;)
        {
            var next = FindMatch(input, at + 1);
            if (match.Length == 0 || next.Length > match.Length)
            {
                // No match, or a longer one starts at the next byte.
                AddLiteral(input[at++]);
                match = next;
                continue;
            }

            AddMatch(match.Length, match.Distance);
            var end = at + match.Length;
            for (at += 2; at < end; at++)
            {
                Remember(input, at);
            }

            match = FindMatch(input, at);
        }
    }

    private void AddLiteral(byte value)
    {
        _tokens[_tokenCount++] = value;
        _literalCounts[value]++;
    }

    private void AddMatch(int length, int distance)
    {
        _tokens[_tokenCount++] = ((uint)length << LengthShift) | (uint)distance;
        _literalCounts[Deflate.FirstLengthSymbol + SymbolOf(Deflate.LengthBase, length)]++;
        _distanceCounts[SymbolOf(Deflate.DistanceBase, distance)]++;
    }

    // The longest text from `at` on that is also before it. Remembers `at`.
    private (int Length, int Distance) FindMatch(ReadOnlySpan<byte> input, int at)
    {
        var before = Remember(input, at);
        var best = (Length: Deflate.ShortestMatch - 1, Distance: 0);
        var most = Math.Min(Deflate.LongestMatch, input.Length - at);
        for (var tries = MostTries; tries > 0 && before != NoPosition && at - before < Deflate.Window; tries--)
        {
            var length = input.Slice(at, most).CommonPrefixLength(input.Slice(before, most));
            if (length > best.Length)
            {
                best = (length, at - before);
            }

            before = _seenBefore[before % Deflate.Window];
        }

        return best.Distance == 0 ? default : best;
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
        _seenBefore[at % Deflate.Window] = before;
        return before;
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

    // --- codes -----------------------------------------------------------

    private void MakeCodes()
    {
        _literals.Fit(_literalCounts, Deflate.LongestCode);
        _distances.Fit(_distanceCounts, Deflate.LongestCode);
        _headerLength = 0;
        _lengthCounts.AsSpan().Clear();
        AddLengths(_literals.Lengths[..LiteralsUsed]);
        AddLengths(_distances.Lengths[..DistancesUsed]);
        _lengths.Fit(_lengthCounts, Deflate.LongestLengthCode);
    }

    private int LiteralsUsed => Math.Max(Deflate.FirstLengthSymbol, _literals.Lengths.LastIndexOfAnyExcept((byte)0) + 1);

    private int DistancesUsed => Math.Max(1, _distances.Lengths.LastIndexOfAnyExcept((byte)0) + 1);

    private int LengthsUsed
    {
        get
        {
            var used = Deflate.CodeLengthOrder.Length;
            while (used > Deflate.FewestLengthCodes && _lengths.Lengths[Deflate.CodeLengthOrder[used - 1]] == 0)
            {
                used--;
            }

            return used;
        }
    }

    // Runs are written as repeats (RFC 1951, 3.2.7).
    private void AddLengths(ReadOnlySpan<byte> lengths)
    {
        while (!lengths.IsEmpty)
        {
            var value = lengths[0];
            var run = lengths.IndexOfAnyExcept(value);
            run = run < 0 ? lengths.Length : run;
            lengths = lengths[run..];
            if (value != 0)
            {
                AddLength(value, 0);
                run--;
            }

            while (run >= 3)
            {
                var (symbol, least, most) = value != 0 ? (Deflate.RepeatLast, 3, 6)
                    : run < 11 ? (Deflate.RepeatZero, 3, 10)
                    : (Deflate.RepeatZeroLong, 11, 138);
                var count = Math.Min(run, most);
                AddLength(symbol, count - least);
                run -= count;
            }

            for (; run > 0; run--)
            {
                AddLength(value, 0);
            }
        }
    }

    private void AddLength(int symbol, int extra)
    {
        _header[_headerLength++] = symbol | (extra << 8);
        _lengthCounts[symbol]++;
    }

    private long HeaderBits()
    {
        long bits = 5 + 5 + 4 + (3 * LengthsUsed);
        for (var symbol = 0; symbol < _lengthCounts.Length; symbol++)
        {
            bits += _lengthCounts[symbol] * (_lengths.Lengths[symbol] + Deflate.RepeatExtraBits(symbol));
        }

        return bits;
    }

    // Without the matches' extra bits: they are the same with any code.
    private long BodyBits(PrefixCode literals, PrefixCode distances) => literals.BitsFor(_literalCounts) + distances.BitsFor(_distanceCounts);

    // --- writing ---------------------------------------------------------

    private void PutHeader()
    {
        var used = LengthsUsed;
        Put((uint)(LiteralsUsed - Deflate.FirstLengthSymbol), 5);
        Put((uint)(DistancesUsed - 1), 5);
        Put((uint)(used - Deflate.FewestLengthCodes), 4);
        for (var i = 0; i < used; i++)
        {
            Put(_lengths.Lengths[Deflate.CodeLengthOrder[i]], 3);
        }

        foreach (var item in _header.AsSpan(0, _headerLength))
        {
            var symbol = item & 0xff;
            PutSymbol(_lengths, symbol);
            Put((uint)(item >> 8), Deflate.RepeatExtraBits(symbol));
        }
    }

    private void PutTokens(PrefixCode literals, PrefixCode distances)
    {
        foreach (var token in _tokens.AsSpan(0, _tokenCount))
        {
            if (token <= byte.MaxValue)
            {
                PutSymbol(literals, (int)token);
                continue;
            }

            var (length, distance) = ((int)(token >> LengthShift), (int)(token & ushort.MaxValue));
            var symbol = SymbolOf(Deflate.LengthBase, length);
            PutSymbol(literals, Deflate.FirstLengthSymbol + symbol);
            Put((uint)(length - Deflate.LengthBase[symbol]), Deflate.LengthExtra[symbol]);
            symbol = SymbolOf(Deflate.DistanceBase, distance);
            PutSymbol(distances, symbol);
            Put((uint)(distance - Deflate.DistanceBase[symbol]), Deflate.DistanceExtra[symbol]);
        }

        PutSymbol(literals, Deflate.EndOfBlock);
    }

    private void PutSymbol(PrefixCode code, int symbol) => Put(code.Bits(symbol), code.Lengths[symbol]);

    private void Put(uint value, int count)
    {
        _bits |= (ulong)value << _bitCount;
        for (_bitCount += count; _bitCount >= 8; _bitCount -= 8)
        {
            _output.Add((byte)_bits);
            _bits >>= 8;
        }
    }

    /// <summary>A canonical Huffman code (RFC 1951, 3.2.2) to write with.</summary>
    private sealed class PrefixCode(int symbols)
    {
        private readonly byte[] _lengths = new byte[symbols];
        private readonly ushort[] _codes = new ushort[symbols];
        private readonly ulong[] _leaves = new ulong[symbols]; // count above symbol, to sort
        private readonly long[] _weights = new long[2 * symbols];
        private readonly int[] _parents = new int[2 * symbols];

        public ReadOnlySpan<byte> Lengths => _lengths;

        /// <summary>The symbol's code, its first bit lowest: codes are written that way round.</summary>
        public uint Bits(int symbol) => _codes[symbol];

        public long BitsFor(ReadOnlySpan<int> counts)
        {
            long bits = 0;
            for (var symbol = 0; symbol < counts.Length; symbol++)
            {
                bits += (long)counts[symbol] * _lengths[symbol];
            }

            return bits;
        }

        public void Set(ReadOnlySpan<byte> lengths)
        {
            lengths.CopyTo(_lengths);
            AssignCodes();
        }

        /// <summary>The shortest code for symbols that occur this often, no longer than <paramref name="longest"/> bits.</summary>
        public void Fit(ReadOnlySpan<int> counts, int longest)
        {
            _lengths.AsSpan().Clear();
            var used = 0;
            for (var symbol = 0; symbol < counts.Length; symbol++)
            {
                if (counts[symbol] > 0)
                {
                    _leaves[used++] = ((ulong)counts[symbol] << 32) | (uint)symbol;
                }
            }

            if (used < 2)
            {
                _lengths[used == 0 ? 0 : (int)(uint)_leaves[0]] = 1; // one code of one bit, even when it is not used
            }
            else
            {
                while (!TryFit(_leaves.AsSpan(0, used), longest))
                {
                    // Closer counts give a flatter tree.
                    foreach (ref var leaf in _leaves.AsSpan(0, used))
                    {
                        leaf = (((leaf >> 33) + 1) << 32) | (uint)leaf;
                    }
                }
            }

            AssignCodes();
        }

        // Huffman's algorithm: joins the two lightest trees until one is left.
        // Joined trees come out in order of weight, so they need no sorting.
        private bool TryFit(Span<ulong> leaves, int longest)
        {
            leaves.Sort();
            for (var i = 0; i < leaves.Length; i++)
            {
                _weights[i] = (long)(leaves[i] >> 32);
            }

            var root = (2 * leaves.Length) - 2;
            var (leaf, joined, leafCount) = (0, leaves.Length, leaves.Length);
            for (var node = leaves.Length; node <= root; node++)
            {
                var first = Lightest(node);
                var second = Lightest(node);
                _weights[node] = _weights[first] + _weights[second];
                (_parents[first], _parents[second]) = (node, node);
            }

            // From the root down, each node's depth takes its weight's place.
            _weights[root] = 0;
            for (var node = root - 1; node >= 0; node--)
            {
                _weights[node] = _weights[_parents[node]] + 1;
            }

            for (var i = 0; i < leaves.Length; i++)
            {
                if (_weights[i] > longest)
                {
                    return false;
                }

                _lengths[(int)(uint)leaves[i]] = (byte)_weights[i];
            }

            return true;

            int Lightest(int end) =>
                joined == end || (leaf < leafCount && _weights[leaf] <= _weights[joined]) ? leaf++ : joined++;
        }

        private void AssignCodes()
        {
            Span<int> next = stackalloc int[Deflate.LongestCode + 2];
            next.Clear();
            foreach (var length in _lengths)
            {
                next[length + 1] += length == 0 ? 0 : 1;
            }

            // The first code of each length follows the last of the one before.
            for (var length = 1; length <= Deflate.LongestCode; length++)
            {
                next[length] = (next[length - 1] + next[length]) << 1;
            }

            for (var symbol = 0; symbol < _lengths.Length; symbol++)
            {
                if (_lengths[symbol] != 0)
                {
                    _codes[symbol] = Reversed(next[_lengths[symbol]]++, _lengths[symbol]);
                }
            }
        }

        private static ushort Reversed(int code, int length)
        {
            var reversed = 0;
            for (var i = 0; i < length; i++)
            {
                reversed = (reversed << 1) | ((code >> i) & 1);
            }

            return (ushort)reversed;
        }
    }
}
/// <summary>Reads a zlib stream, whatever codes it uses. Allocates nothing, where .NET's ZLibStream does for every use.</summary>
internal sealed class ZlibDecompressor
{
    private readonly HuffmanCode _literals = new(Deflate.LengthSymbols);
    private readonly HuffmanCode _distances = new(Deflate.DistanceSymbols + 2); // the fixed code has two more, never used
    private readonly HuffmanCode _lengths = new(Deflate.CodeLengthOrder.Length);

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
        Deflate.FixedLiteralLengths(lengths);
        Span<byte> distances = stackalloc byte[Deflate.DistanceSymbols + 2];
        distances.Fill(Deflate.FixedDistanceLength);
        return _literals.Set(lengths) && _distances.Set(distances);
    }

    // RFC 1951, 3.2.7: the codes' lengths come first, themselves coded.
    private bool ReadCodes(ref BitReader bits)
    {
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
            lengths[Deflate.CodeLengthOrder[i]] = (byte)bits.Take(3);
        }

        if (!_lengths.Set(lengths[..Deflate.CodeLengthOrder.Length]))
        {
            return false;
        }

        lengths.Clear();
        for (var at = 0; at < literals + distances;)
        {
            var symbol = _lengths.Read(ref bits);
            if (symbol < 0 || bits.IsPastEnd || (symbol == Deflate.RepeatLast && at == 0))
            {
                return false;
            }

            if (symbol < Deflate.RepeatLast)
            {
                lengths[at++] = (byte)symbol;
                continue;
            }

            var value = symbol == Deflate.RepeatLast ? lengths[at - 1] : (byte)0;
            var count = symbol switch
            {
                Deflate.RepeatLast => 3 + bits.Take(2),
                Deflate.RepeatZero => 3 + bits.Take(3),
                Deflate.RepeatZeroLong => 11 + bits.Take(7),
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
