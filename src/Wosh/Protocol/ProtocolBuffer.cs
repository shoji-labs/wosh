namespace Wosh.Protocol;

/// <summary>Writes a protocol-buffers message: numbers as varints, the rest length-prefixed.</summary>
internal sealed class ProtocolBufferWriter
{
    private readonly List<byte> _bytes = [];

    public byte[] ToArray() => _bytes.ToArray();

    public void Number(int field, ulong value)
    {
        Varint((ulong)field << 3);
        Varint(value);
    }

    public void Bytes(int field, ReadOnlySpan<byte> value)
    {
        Varint(((ulong)field << 3) | ProtocolBufferReader.LengthPrefixed);
        Varint((ulong)value.Length);
        _bytes.AddRange(value);
    }

    private void Varint(ulong value)
    {
        for (; value >= 0x80; value >>= 7)
        {
            _bytes.Add((byte)(value | 0x80));
        }

        _bytes.Add((byte)value);
    }
}

/// <summary>
/// Reads a message's fields in order. It stops at the first malformed one and
/// says so in <see cref="IsMalformed"/>.
/// </summary>
internal ref struct ProtocolBufferReader(ReadOnlySpan<byte> bytes)
{
    public const int LengthPrefixed = 2;
    private const int VarintType = 0, Fixed64Type = 1, Fixed32Type = 5;

    private ReadOnlySpan<byte> _rest = bytes;

    public bool IsMalformed { get; private set; }

    public int Field { get; private set; }

    /// <summary>The value of a number field; 0 for any other.</summary>
    public ulong Number { get; private set; }

    /// <summary>The value of any field that is not a number.</summary>
    public ReadOnlySpan<byte> Bytes { get; private set; }

    public bool Next()
    {
        if (_rest.IsEmpty || IsMalformed)
        {
            return false;
        }

        IsMalformed = !ReadField();
        return !IsMalformed;
    }

    private bool ReadField()
    {
        Number = 0;
        Bytes = default;
        if (!Varint(out var tag) || tag >> 3 > int.MaxValue)
        {
            return false;
        }

        Field = (int)(tag >> 3);
        switch (tag & 7)
        {
            case VarintType:
                if (!Varint(out var number))
                {
                    return false;
                }

                Number = number;
                return true;
            case LengthPrefixed:
                return Varint(out var length) && Take(length);
            case Fixed64Type:
                return Take(sizeof(ulong));
            case Fixed32Type:
                return Take(sizeof(uint));
            default:
                return false;
        }
    }

    private bool Take(ulong length)
    {
        if (length > (ulong)_rest.Length)
        {
            return false;
        }

        Bytes = _rest[..(int)length];
        _rest = _rest[(int)length..];
        return true;
    }

    private bool Varint(out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && !_rest.IsEmpty; shift += 7)
        {
            var next = _rest[0];
            _rest = _rest[1..];
            value |= (ulong)(next & 0x7f) << shift;
            if (next < 0x80)
            {
                return true;
            }
        }

        return false;
    }
}
