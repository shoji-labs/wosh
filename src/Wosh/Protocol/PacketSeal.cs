using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace Wosh.Protocol;

/// <summary>What one packet from the client carried.</summary>
public sealed record Packet(ulong Sequence, ushort Timestamp, ushort TimestampReply, byte[] Payload);

/// <summary>
/// The encryption of every packet: AES-128-OCB (RFC 7253) with a 128-bit tag.
/// On the wire a packet is an 8-byte nonce, then the sealed timestamps and
/// payload.
/// </summary>
public sealed class PacketSeal
{
    public const int KeyBytes = 16;

    private const int NonceBytes = 8;
    private const int TagBytes = 16;
    private const int TimestampsBytes = 2 * sizeof(ushort);

    // OCB takes 12 bytes: 4 zeros, then the 8 sent.
    private const int CipherNonceBytes = 12;

    // The nonce's top bit says who sent the packet: set for the server.
    private const ulong FromServer = 1UL << 63;

    private readonly KeyParameter _key;
    private ulong _nextSequence;

    public PacketSeal(byte[] key)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(key.Length, KeyBytes);
        _key = new KeyParameter(key);
    }

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    /// <summary>The key as the client is told it: base64 without its padding, 22 characters.</summary>
    public static string KeyText(byte[] key) => Convert.ToBase64String(key).TrimEnd('=');

    /// <summary>A packet to the client. Each takes the next sequence number, so no nonce is ever used twice.</summary>
    public byte[] Seal(ushort timestamp, ushort timestampReply, ReadOnlySpan<byte> payload)
    {
        var plain = new byte[TimestampsBytes + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(plain, timestamp);
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(sizeof(ushort)), timestampReply);
        payload.CopyTo(plain.AsSpan(TimestampsBytes));
        return SealWith(FromServer | _nextSequence++, plain);
    }

    /// <summary>The packet, or null when the client holding the key did not send it.</summary>
    public Packet? Open(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < NonceBytes + TimestampsBytes + TagBytes)
        {
            return null;
        }

        var nonce = BinaryPrimitives.ReadUInt64BigEndian(packet);
        if ((nonce & FromServer) != 0)
        {
            return null;
        }

        var cipher = CipherFor(nonce, forEncryption: false);
        var plain = new byte[packet.Length - NonceBytes - TagBytes];
        try
        {
            var written = cipher.ProcessBytes(packet[NonceBytes..], plain);
            cipher.DoFinal(plain.AsSpan(written));
        }
        catch (InvalidCipherTextException)
        {
            return null; // the only way Bouncy Castle reports a tag that does not match
        }

        return new Packet(
            nonce,
            BinaryPrimitives.ReadUInt16BigEndian(plain),
            BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(sizeof(ushort))),
            plain[TimestampsBytes..]);
    }

    internal byte[] SealWith(ulong nonce, ReadOnlySpan<byte> plain)
    {
        var cipher = CipherFor(nonce, forEncryption: true);
        var packet = new byte[NonceBytes + plain.Length + TagBytes];
        BinaryPrimitives.WriteUInt64BigEndian(packet, nonce);
        var written = cipher.ProcessBytes(plain, packet.AsSpan(NonceBytes));
        cipher.DoFinal(packet.AsSpan(NonceBytes + written));
        return packet;
    }

    private OcbBlockCipher CipherFor(ulong nonce, bool forEncryption)
    {
        var cipherNonce = new byte[CipherNonceBytes];
        BinaryPrimitives.WriteUInt64BigEndian(cipherNonce.AsSpan(CipherNonceBytes - NonceBytes), nonce);
        var cipher = new OcbBlockCipher(new AesEngine(), new AesEngine());
        cipher.Init(forEncryption, new AeadParameters(_key, TagBytes * 8, cipherNonce));
        return cipher;
    }
}
