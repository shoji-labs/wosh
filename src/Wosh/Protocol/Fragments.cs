using System.Buffers.Binary;

namespace Wosh.Protocol;

/// <summary>
/// An instruction travels compressed (zlib) and cut into fragments that fit a
/// packet. Each has the instruction's 8-byte id and a 2-byte position whose
/// top bit marks the last.
/// </summary>
internal sealed class FragmentSplitter
{
    internal const int HeaderBytes = sizeof(ulong) + sizeof(ushort);
    internal const int LastFragment = 1 << 15;

    // A path carries at least 1280 bytes. IP, UDP, the nonce, the tag, the
    // timestamps and the header take 66; the rest is room for a VPN's own.
    internal const int ContentsBytes = 1100;

    private readonly ZlibCompressor _zlib = new();
    private readonly ReusableBuffer _instruction = new();
    private readonly ReusableBuffer _compressed = new();
    private readonly byte[] _fragment = new byte[HeaderBytes + ContentsBytes];
    private ulong _id;
    private int _next;

    /// <summary>Starts on <paramref name="instruction"/>; <see cref="Next"/> then gives its fragments.</summary>
    public void Start(ulong id, in Instruction instruction)
    {
        (_id, _next) = (id, 0);
        _instruction.Clear();
        instruction.WriteTo(_instruction);
        _compressed.Clear();
        _zlib.Compress(_instruction.Written, _compressed);
    }

    /// <summary>The next fragment, valid until the one after; false when there are no more.</summary>
    public bool Next(out ReadOnlySpan<byte> fragment)
    {
        var start = _next * ContentsBytes;
        if (start >= _compressed.Length)
        {
            fragment = default;
            return false;
        }

        var part = _compressed.Written[start..Math.Min(start + ContentsBytes, _compressed.Length)];
        var isLast = start + part.Length == _compressed.Length;
        BinaryPrimitives.WriteUInt64BigEndian(_fragment, _id);
        BinaryPrimitives.WriteUInt16BigEndian(_fragment.AsSpan(sizeof(ulong)), (ushort)(_next | (isLast ? LastFragment : 0)));
        part.CopyTo(_fragment.AsSpan(HeaderBytes));
        _next++;
        fragment = _fragment.AsSpan(0, HeaderBytes + part.Length);
        return true;
    }
}

/// <summary>Collects the fragments of the newest instruction, in any order.</summary>
internal sealed class FragmentAssembly
{
    // A client sends keys and sizes. The limits keep a small packet from
    // growing into all of memory.
    private const int MaxInstructionBytes = 4 * 1024 * 1024;
    private const int MaxFragments = MaxInstructionBytes / FragmentSplitter.ContentsBytes;

    private readonly ZlibDecompressor _zlib = new();
    private readonly ReusableBuffer _arrived = new(); // the fragments' contents, as they came
    private readonly ReusableBuffer _compressed = new();
    private readonly ReusableBuffer _instruction = new();
    private readonly List<(int Index, int Start, int Length)> _parts = [];
    private ulong _id;
    private int? _count;

    /// <summary>Whether this fragment was the last one missing; <paramref name="instruction"/> is then the whole, valid until the next call.</summary>
    public bool Add(ReadOnlySpan<byte> fragment, out ReadOnlySpan<byte> instruction)
    {
        instruction = default;
        if (fragment.Length < FragmentSplitter.HeaderBytes)
        {
            return false;
        }

        var id = BinaryPrimitives.ReadUInt64BigEndian(fragment);
        var position = BinaryPrimitives.ReadUInt16BigEndian(fragment[sizeof(ulong)..]);
        var index = position & ~FragmentSplitter.LastFragment;
        if (index >= MaxFragments)
        {
            return false;
        }

        if (id != _id)
        {
            StartOver(id);
        }

        Keep(index, fragment[FragmentSplitter.HeaderBytes..]);
        if ((position & FragmentSplitter.LastFragment) != 0)
        {
            _count = index + 1;
        }

        if (_parts.Count != _count)
        {
            return false;
        }

        _compressed.Clear();
        foreach (var (_, start, length) in _parts)
        {
            _compressed.Add(_arrived.Written.Slice(start, length));
        }

        StartOver(id);
        _instruction.Clear();
        if (!_zlib.TryDecompress(_compressed.Written, _instruction, MaxInstructionBytes))
        {
            return false;
        }

        instruction = _instruction.Written;
        return true;
    }

    // In order of index; one that is there already is a repeat.
    private void Keep(int index, ReadOnlySpan<byte> contents)
    {
        var at = _parts.Count;
        while (at > 0 && _parts[at - 1].Index >= index)
        {
            at--;
            if (_parts[at].Index == index)
            {
                return;
            }
        }

        _parts.Insert(at, (index, _arrived.Length, contents.Length));
        _arrived.Add(contents);
    }

    private void StartOver(ulong id)
    {
        _parts.Clear();
        _arrived.Clear();
        _count = null;
        _id = id;
    }
}
