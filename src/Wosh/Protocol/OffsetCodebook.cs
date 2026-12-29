using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;

namespace Wosh.Protocol;

/// <summary>
/// AES-OCB (RFC 7253) with a 128-bit tag, a 96-bit nonce and no associated
/// data. Bouncy Castle does the AES. Its own OCB mode allocates for every
/// packet; this one allocates nothing, and the tests hold it to the same
/// answers. The names are the RFC's.
/// </summary>
internal sealed class OffsetCodebook
{
    public const int KeyBytes = 16;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;

    private const int BlockBytes = 16;

    // Enough for 2^32 blocks, far beyond a datagram.
    private const int Doublings = 32;

    private readonly IBlockCipher _encipher = AesUtilities.CreateEngine();
    private readonly IBlockCipher _decipher = AesUtilities.CreateEngine();
    private readonly UInt128 _lStar;
    private readonly UInt128 _lDollar;
    private readonly UInt128[] _l = new UInt128[Doublings];

    public OffsetCodebook(ReadOnlySpan<byte> key)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(key.Length, KeyBytes);
        var parameter = new KeyParameter(key);
        _encipher.Init(forEncryption: true, parameter);
        _decipher.Init(forEncryption: false, parameter);
        _lStar = Apply(_encipher, 0);
        _lDollar = Double(_lStar);
        _l[0] = Double(_lDollar);
        for (var i = 1; i < Doublings; i++)
        {
            _l[i] = Double(_l[i - 1]);
        }
    }

    /// <summary>Encrypts <paramref name="plain"/>, and puts the tag after it. The nonce must never have been used with this key.</summary>
    public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain, Span<byte> sealedText)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(sealedText.Length, plain.Length + TagBytes);
        var offset = FirstOffset(nonce);
        UInt128 checksum = 0;
        var whole = plain.Length / BlockBytes;
        for (var i = 1; i <= whole; i++)
        {
            var at = (i - 1) * BlockBytes;
            var block = BinaryPrimitives.ReadUInt128BigEndian(plain[at..]);
            offset ^= _l[BitOperations.TrailingZeroCount(i)];
            checksum ^= block;
            BinaryPrimitives.WriteUInt128BigEndian(sealedText[at..], offset ^ Apply(_encipher, block ^ offset));
        }

        var rest = plain[(whole * BlockBytes)..];
        if (!rest.IsEmpty)
        {
            offset ^= _lStar;
            checksum ^= Padded(rest);
            Xor(rest, Apply(_encipher, offset), sealedText[(whole * BlockBytes)..]);
        }

        BinaryPrimitives.WriteUInt128BigEndian(sealedText[plain.Length..], Apply(_encipher, checksum ^ offset ^ _lDollar));
    }

    /// <summary>Decrypts into <paramref name="plain"/>. False, with nothing left there, when the tag does not match.</summary>
    public bool TryOpen(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedText, Span<byte> plain)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(sealedText.Length, plain.Length + TagBytes);
        var offset = FirstOffset(nonce);
        UInt128 checksum = 0;
        var whole = plain.Length / BlockBytes;
        for (var i = 1; i <= whole; i++)
        {
            var at = (i - 1) * BlockBytes;
            offset ^= _l[BitOperations.TrailingZeroCount(i)];
            var block = offset ^ Apply(_decipher, BinaryPrimitives.ReadUInt128BigEndian(sealedText[at..]) ^ offset);
            checksum ^= block;
            BinaryPrimitives.WriteUInt128BigEndian(plain[at..], block);
        }

        var rest = plain[(whole * BlockBytes)..];
        if (!rest.IsEmpty)
        {
            offset ^= _lStar;
            Xor(sealedText.Slice(whole * BlockBytes, rest.Length), Apply(_encipher, offset), rest);
            checksum ^= Padded(rest);
        }

        Span<byte> tag = stackalloc byte[TagBytes];
        BinaryPrimitives.WriteUInt128BigEndian(tag, Apply(_encipher, checksum ^ offset ^ _lDollar));
        if (CryptographicOperations.FixedTimeEquals(tag, sealedText[plain.Length..]))
        {
            return true;
        }

        CryptographicOperations.ZeroMemory(plain);
        return false;
    }

    // Offset_0: from the nonce, by way of Ktop and Stretch.
    private UInt128 FirstOffset(ReadOnlySpan<byte> nonce)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(nonce.Length, NonceBytes);
        const int bottomMask = 0x3f;
        Span<byte> block = stackalloc byte[BlockBytes];
        block.Clear(); // the first 7 bits are the tag's length modulo 128: 0
        block[BlockBytes - NonceBytes - 1] = 1;
        nonce.CopyTo(block[(BlockBytes - NonceBytes)..]);
        var bottom = block[^1] & bottomMask;
        block[^1] &= unchecked((byte)~bottomMask);

        var ktop = Apply(_encipher, BinaryPrimitives.ReadUInt128BigEndian(block));
        var stretch = (ulong)(ktop >> 64) ^ (ulong)(ktop >> 56); // the 64 bits that follow Ktop
        return bottom == 0 ? ktop : (ktop << bottom) | (stretch >> (64 - bottom));
    }

    // Multiplication by x in GF(2^128).
    private static UInt128 Double(UInt128 value) => (value << 1) ^ ((value >> 127) * 0x87);

    // The last, short block: its bytes, a 1 bit, zeros.
    private static UInt128 Padded(ReadOnlySpan<byte> rest)
    {
        Span<byte> block = stackalloc byte[BlockBytes];
        block.Clear();
        rest.CopyTo(block);
        block[rest.Length] = 0x80;
        return BinaryPrimitives.ReadUInt128BigEndian(block);
    }

    private static void Xor(ReadOnlySpan<byte> text, UInt128 pad, Span<byte> output)
    {
        Span<byte> bytes = stackalloc byte[BlockBytes];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, pad);
        for (var i = 0; i < text.Length; i++)
        {
            output[i] = (byte)(text[i] ^ bytes[i]);
        }
    }

    private static UInt128 Apply(IBlockCipher cipher, UInt128 value)
    {
        Span<byte> input = stackalloc byte[BlockBytes];
        Span<byte> output = stackalloc byte[BlockBytes];
        BinaryPrimitives.WriteUInt128BigEndian(input, value);
        cipher.ProcessBlock(input, output);
        return BinaryPrimitives.ReadUInt128BigEndian(output);
    }
}
