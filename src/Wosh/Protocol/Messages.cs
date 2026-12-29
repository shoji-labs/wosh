namespace Wosh.Protocol;

/// <summary>A terminal's size in cells.</summary>
public readonly record struct ScreenSize(int Columns, int Rows);

/// <summary>
/// One step of synchronisation: <see cref="Diff"/> turns the receiver's state
/// <see cref="OldNumber"/> into <see cref="NewNumber"/>.
/// </summary>
internal readonly ref struct Instruction(ulong oldNumber, ulong newNumber, ulong ackNumber, ulong throwawayNumber, ReadOnlySpan<byte> diff)
{
    /// <summary>The state number that means "this side is ending the session".</summary>
    public const ulong Shutdown = ulong.MaxValue;

    private const ulong ProtocolVersion = 2;
    private const int VersionField = 1, OldField = 2, NewField = 3, AckField = 4, ThrowawayField = 5, DiffField = 6;

    public ulong OldNumber { get; } = oldNumber;

    public ulong NewNumber { get; } = newNumber;

    public ulong AckNumber { get; } = ackNumber;

    public ulong ThrowawayNumber { get; } = throwawayNumber;

    public ReadOnlySpan<byte> Diff { get; } = diff;

    public void WriteTo(ReusableBuffer output)
    {
        ProtocolBufferWriter.Number(output, VersionField, ProtocolVersion);
        ProtocolBufferWriter.Number(output, OldField, OldNumber);
        ProtocolBufferWriter.Number(output, NewField, NewNumber);
        ProtocolBufferWriter.Number(output, AckField, AckNumber);
        ProtocolBufferWriter.Number(output, ThrowawayField, ThrowawayNumber);
        ProtocolBufferWriter.Bytes(output, DiffField, Diff);
    }

    /// <summary>Whether <paramref name="bytes"/> are an instruction of this protocol version, which then points into them.</summary>
    public static bool TryParse(ReadOnlySpan<byte> bytes, out Instruction instruction)
    {
        ulong version = 0, oldNumber = 0, newNumber = 0, ack = 0, throwaway = 0;
        ReadOnlySpan<byte> diff = [];
        var reader = new ProtocolBufferReader(bytes);
        while (reader.Next())
        {
            switch (reader.Field)
            {
                case VersionField: version = reader.Number; break;
                case OldField: oldNumber = reader.Number; break;
                case NewField: newNumber = reader.Number; break;
                case AckField: ack = reader.Number; break;
                case ThrowawayField: throwaway = reader.Number; break;
                case DiffField: diff = reader.Bytes; break;
            }
        }

        instruction = new Instruction(oldNumber, newNumber, ack, throwaway, diff);
        return !reader.IsMalformed && version == ProtocolVersion;
    }
}

/// <summary>
/// What the two sides' diffs hold: a list of items, each terminal bytes, a
/// size, or (from the server) the client state its output answers. Keys and
/// output have the same shape.
/// </summary>
internal static class TerminalDiff
{
    public const int ItemField = 1;
    public const int BytesField = 2, ResizeField = 3, EchoAckField = 7;
    public const int BytesValueField = 4, WidthField = 5, HeightField = 6, EchoAckValueField = 8;

    public static void AddOutput(ReusableBuffer diff, ReadOnlySpan<byte> bytes)
    {
        Item(diff, BytesField, ProtocolBufferWriter.BytesSize(BytesValueField, bytes.Length));
        ProtocolBufferWriter.Bytes(diff, BytesValueField, bytes);
    }

    public static void AddResize(ReusableBuffer diff, ScreenSize size)
    {
        var (width, height) = ((ulong)size.Columns, (ulong)size.Rows);
        Item(diff, ResizeField, ProtocolBufferWriter.NumberSize(WidthField, width) + ProtocolBufferWriter.NumberSize(HeightField, height));
        ProtocolBufferWriter.Number(diff, WidthField, width);
        ProtocolBufferWriter.Number(diff, HeightField, height);
    }

    public static void AddEchoAck(ReusableBuffer diff, ulong clientState)
    {
        Item(diff, EchoAckField, ProtocolBufferWriter.NumberSize(EchoAckValueField, clientState));
        ProtocolBufferWriter.Number(diff, EchoAckValueField, clientState);
    }

    private static void Item(ReusableBuffer diff, int field, int length)
    {
        ProtocolBufferWriter.Header(diff, ItemField, ProtocolBufferWriter.BytesSize(field, length));
        ProtocolBufferWriter.Header(diff, field, length);
    }
}

/// <summary>Reads what the user did from a client's diff, in order: bytes typed, or a new terminal size.</summary>
internal ref struct UserEventReader(ReadOnlySpan<byte> diff)
{
    private ProtocolBufferReader _items = new(diff);
    private ProtocolBufferReader _item;

    public bool IsMalformed { get; private set; }

    /// <summary>The new size, or null when the event is <see cref="Keys"/>.</summary>
    public ScreenSize? Size { get; private set; }

    public ReadOnlySpan<byte> Keys { get; private set; }

    /// <summary>Whether every event of <paramref name="diff"/> can be read.</summary>
    public static bool CanRead(ReadOnlySpan<byte> diff)
    {
        var reader = new UserEventReader(diff);
        while (reader.Next())
        {
        }

        return !reader.IsMalformed;
    }

    public bool Next()
    {
        while (!IsMalformed && !_item.Next())
        {
            if (_item.IsMalformed || !_items.Next())
            {
                IsMalformed = _item.IsMalformed || _items.IsMalformed;
                return false;
            }

            _item = new ProtocolBufferReader(_items.Bytes);
        }

        IsMalformed = IsMalformed || !(_item.Field switch
        {
            TerminalDiff.BytesField => ReadKeys(_item.Bytes),
            TerminalDiff.ResizeField => ReadSize(_item.Bytes),
            _ => false,
        });
        return !IsMalformed;
    }

    private bool ReadKeys(ReadOnlySpan<byte> body)
    {
        Size = null;
        Keys = default;
        var reader = new ProtocolBufferReader(body);
        while (reader.Next())
        {
            if (reader.Field == TerminalDiff.BytesValueField)
            {
                Keys = reader.Bytes;
            }
        }

        return !reader.IsMalformed;
    }

    private bool ReadSize(ReadOnlySpan<byte> body)
    {
        ulong width = 0, height = 0;
        var reader = new ProtocolBufferReader(body);
        while (reader.Next())
        {
            switch (reader.Field)
            {
                case TerminalDiff.WidthField: width = reader.Number; break;
                case TerminalDiff.HeightField: height = reader.Number; break;
            }
        }

        Size = new ScreenSize((int)width, (int)height);
        return !reader.IsMalformed && IsUsable(width) && IsUsable(height);
    }

    // Far beyond any real terminal; it bounds the screen a packet can ask for.
    private static bool IsUsable(ulong cells) => cells is >= 1 and <= 1000;
}
