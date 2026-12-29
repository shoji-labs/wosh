using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Wosh.Protocol;

/// <summary>What one packet from the client carried.</summary>
internal readonly ref struct Packet(ulong sequence, ushort timestamp, ushort timestampReply, ReadOnlySpan<byte> payload)
{
    public ulong Sequence { get; } = sequence;

    public ushort Timestamp { get; } = timestamp;

    public ushort TimestampReply { get; } = timestampReply;

    public ReadOnlySpan<byte> Payload { get; } = payload;
}

/// <summary>
/// The encryption of every packet: AES-128-OCB (RFC 7253) with a 128-bit tag.
/// On the wire a packet is an 8-byte nonce, then the sealed timestamps and
/// payload. What it returns is valid until the next call of the same method.
/// </summary>
internal sealed class PacketSeal(byte[] key)
{
    private const int LargestDatagram = 65535;
    private const int NonceBytes = 8;
    private const int TimestampsBytes = 2 * sizeof(ushort);

    // The nonce's top bit says who sent the packet: set for the server.
    private const ulong FromServer = 1UL << 63;

    private readonly OffsetCodebook _cipher = new(key);
    private readonly byte[] _toSeal = new byte[LargestDatagram];
    private readonly byte[] _sealed = new byte[LargestDatagram];
    private readonly byte[] _opened = new byte[LargestDatagram];
    private ulong _nextSequence;

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(OffsetCodebook.KeyBytes);

    /// <summary>The key as the client is told it: base64 without its padding, 22 characters.</summary>
    public static string KeyText(byte[] key) => Convert.ToBase64String(key).TrimEnd('=');

    /// <summary>A packet to the client. Each takes the next sequence number, so no nonce is ever used twice.</summary>
    public ReadOnlySpan<byte> Seal(ushort timestamp, ushort timestampReply, ReadOnlySpan<byte> payload) =>
        SealWith(FromServer | _nextSequence++, timestamp, timestampReply, payload);

    /// <summary>Whether the client holding the key sent <paramref name="datagram"/>, and what it carried.</summary>
    public bool TryOpen(ReadOnlySpan<byte> datagram, out Packet packet)
    {
        packet = default;
        if (datagram.Length < NonceBytes + TimestampsBytes + OffsetCodebook.TagBytes)
        {
            return false;
        }

        var nonce = BinaryPrimitives.ReadUInt64BigEndian(datagram);
        Span<byte> cipherNonce = stackalloc byte[OffsetCodebook.NonceBytes];
        Expand(nonce, cipherNonce);
        var plain = _opened.AsSpan(0, datagram.Length - NonceBytes - OffsetCodebook.TagBytes);
        if ((nonce & FromServer) != 0 || !_cipher.TryOpen(cipherNonce, datagram[NonceBytes..], plain))
        {
            return false;
        }

        packet = new Packet(
            nonce,
            BinaryPrimitives.ReadUInt16BigEndian(plain),
            BinaryPrimitives.ReadUInt16BigEndian(plain[sizeof(ushort)..]),
            plain[TimestampsBytes..]);
        return true;
    }

    internal ReadOnlySpan<byte> SealWith(ulong nonce, ushort timestamp, ushort timestampReply, ReadOnlySpan<byte> payload)
    {
        var plain = _toSeal.AsSpan(0, TimestampsBytes + payload.Length);
        BinaryPrimitives.WriteUInt16BigEndian(plain, timestamp);
        BinaryPrimitives.WriteUInt16BigEndian(plain[sizeof(ushort)..], timestampReply);
        payload.CopyTo(plain[TimestampsBytes..]);

        Span<byte> cipherNonce = stackalloc byte[OffsetCodebook.NonceBytes];
        Expand(nonce, cipherNonce);
        var datagram = _sealed.AsSpan(0, NonceBytes + plain.Length + OffsetCodebook.TagBytes);
        BinaryPrimitives.WriteUInt64BigEndian(datagram, nonce);
        _cipher.Seal(cipherNonce, plain, datagram[NonceBytes..]);
        return datagram;
    }

    // The cipher takes 12 bytes: 4 zeros, then the 8 sent.
    private static void Expand(ulong nonce, Span<byte> cipherNonce)
    {
        cipherNonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(cipherNonce[(OffsetCodebook.NonceBytes - NonceBytes)..], nonce);
    }
}
