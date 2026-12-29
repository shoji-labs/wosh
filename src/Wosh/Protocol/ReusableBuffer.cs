namespace Wosh.Protocol;

/// <summary>Bytes written one after another into memory that is kept: once it has grown to what is needed, writing allocates nothing.</summary>
internal sealed class ReusableBuffer
{
    private const int FirstCapacity = 1024;

    private byte[] _bytes = new byte[FirstCapacity];

    public int Length { get; private set; }

    /// <summary>What was written; valid until the next write.</summary>
    public ReadOnlySpan<byte> Written => _bytes.AsSpan(0, Length);

    public void Clear() => Length = 0;

    public void Add(byte value)
    {
        Reserve(1)[0] = value;
        Length++;
    }

    public void Add(ReadOnlySpan<byte> values)
    {
        values.CopyTo(Reserve(values.Length));
        Length += values.Length;
    }

    /// <summary>Repeats <paramref name="count"/> bytes from <paramref name="distance"/> back; the two may overlap, as in deflate.</summary>
    public void Repeat(int distance, int count)
    {
        var target = Reserve(count);
        for (var i = 0; i < count; i++)
        {
            target[i] = _bytes[Length - distance + i];
        }

        Length += count;
    }

    private Span<byte> Reserve(int count)
    {
        if (Length + count > _bytes.Length)
        {
            Array.Resize(ref _bytes, Math.Max(Length + count, _bytes.Length * 2));
        }

        return _bytes.AsSpan(Length, count);
    }
}
