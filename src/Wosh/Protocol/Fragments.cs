using System.Buffers.Binary;
using System.IO.Compression;

namespace Wosh.Protocol;

/// <summary>
/// An instruction travels compressed (zlib) and cut into fragments that fit a
/// packet. Each has the instruction's 8-byte id and a 2-byte position whose
/// top bit marks the last.
/// </summary>
public static class Fragments
{
    internal const int HeaderBytes = sizeof(ulong) + sizeof(ushort);
    internal const int LastFragment = 1 << 15;

    // A path carries at least 1280 bytes. IP, UDP, the nonce, the tag, the
    // timestamps and the header take 66; the rest is room for a VPN's own.
    internal const int ContentsBytes = 1100;

    public static List<byte[]> Split(ulong id, byte[] instruction)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(instruction);
        }

        var fragments = new List<byte[]>();
        var contents = compressed.ToArray();
        for (var start = 0; start < contents.Length; start += ContentsBytes)
        {
            var part = contents.AsSpan(start, Math.Min(ContentsBytes, contents.Length - start));
            var isLast = start + part.Length == contents.Length;
            var fragment = new byte[HeaderBytes + part.Length];
            BinaryPrimitives.WriteUInt64BigEndian(fragment, id);
            BinaryPrimitives.WriteUInt16BigEndian(fragment.AsSpan(sizeof(ulong)), (ushort)(fragments.Count | (isLast ? LastFragment : 0)));
            part.CopyTo(fragment.AsSpan(HeaderBytes));
            fragments.Add(fragment);
        }

        return fragments;
    }
}

/// <summary>Collects the fragments of the newest instruction, in any order.</summary>
public sealed class FragmentAssembly
{
    // A client sends keys and sizes. The limits keep a small packet from
    // growing into all of memory.
    private const int MaxInstructionBytes = 4 * 1024 * 1024;
    private const int MaxFragments = MaxInstructionBytes / Fragments.ContentsBytes;

    private readonly SortedDictionary<int, byte[]> _parts = [];
    private ulong _id;
    private int? _count;

    /// <summary>The instruction's bytes when this fragment was the last one missing; otherwise null.</summary>
    public byte[]? Add(ReadOnlySpan<byte> fragment)
    {
        if (fragment.Length < Fragments.HeaderBytes)
        {
            return null;
        }

        var id = BinaryPrimitives.ReadUInt64BigEndian(fragment);
        var position = BinaryPrimitives.ReadUInt16BigEndian(fragment[sizeof(ulong)..]);
        var index = position & ~Fragments.LastFragment;
        if (index >= MaxFragments)
        {
            return null;
        }

        if (id != _id)
        {
            StartOver(id);
        }

        _parts[index] = fragment[Fragments.HeaderBytes..].ToArray();
        if ((position & Fragments.LastFragment) != 0)
        {
            _count = index + 1;
        }

        if (_parts.Count != _count)
        {
            return null;
        }

        var compressed = _parts.Values.SelectMany(part => part).ToArray();
        StartOver(id);
        return Inflate(compressed);
    }

    private void StartOver(ulong id)
    {
        _parts.Clear();
        _count = null;
        _id = id;
    }

    private static byte[]? Inflate(byte[] compressed)
    {
        using var zlib = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
        var bytes = new byte[MaxInstructionBytes];
        try
        {
            var length = zlib.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return length == bytes.Length ? null : bytes[..length];
        }
        catch (InvalidDataException)
        {
            return null; // not zlib; there is no other way to ask
        }
    }
}
