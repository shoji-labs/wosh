namespace Wosh.Protocol;

/// <summary>A terminal's size in cells.</summary>
public readonly record struct ScreenSize(int Columns, int Rows);

/// <summary>
/// One step of synchronisation: <see cref="Diff"/> turns the receiver's state
/// <see cref="OldNumber"/> into <see cref="NewNumber"/>.
/// </summary>
public sealed record Instruction(ulong OldNumber, ulong NewNumber, ulong AckNumber, ulong ThrowawayNumber, byte[] Diff)
{
    /// <summary>The state number that means "this side is ending the session".</summary>
    public const ulong Shutdown = ulong.MaxValue;

    private const ulong ProtocolVersion = 2;
    private const int VersionField = 1, OldField = 2, NewField = 3, AckField = 4, ThrowawayField = 5, DiffField = 6;

    public byte[] ToBytes()
    {
        var writer = new ProtocolBufferWriter();
        writer.Number(VersionField, ProtocolVersion);
        writer.Number(OldField, OldNumber);
        writer.Number(NewField, NewNumber);
        writer.Number(AckField, AckNumber);
        writer.Number(ThrowawayField, ThrowawayNumber);
        writer.Bytes(DiffField, Diff);
        return writer.ToArray();
    }

    /// <summary>The instruction, or null when it is malformed or of another protocol version.</summary>
    public static Instruction? Parse(ReadOnlySpan<byte> bytes)
    {
        ulong version = 0, oldNumber = 0, newNumber = 0, ack = 0, throwaway = 0;
        byte[] diff = [];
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
                case DiffField: diff = reader.Bytes.ToArray(); break;
            }
        }

        return reader.IsMalformed || version != ProtocolVersion ? null : new Instruction(oldNumber, newNumber, ack, throwaway, diff);
    }
}

/// <summary>Something the user did.</summary>
public abstract record UserEvent;

/// <summary>Bytes typed.</summary>
public sealed record KeysTyped(byte[] Keys) : UserEvent;

/// <summary>The client's terminal has a new size.</summary>
public sealed record TerminalResized(ScreenSize Size) : UserEvent;

/// <summary>
/// What the two sides' diffs hold: a list of items, each terminal bytes, a
/// size, or (from the server) the client state its output answers. Keys and
/// output have the same shape.
/// </summary>
public sealed class TerminalDiff
{
    private const int ItemField = 1;
    private const int BytesField = 2, ResizeField = 3, EchoAckField = 7;
    private const int BytesValueField = 4, WidthField = 5, HeightField = 6, EchoAckValueField = 8;

    private readonly ProtocolBufferWriter _items = new();

    public byte[] ToBytes() => _items.ToArray();

    public void Output(ReadOnlySpan<byte> bytes)
    {
        var value = new ProtocolBufferWriter();
        value.Bytes(BytesValueField, bytes);
        Add(BytesField, value);
    }

    public void Resize(ScreenSize size)
    {
        var value = new ProtocolBufferWriter();
        value.Number(WidthField, (ulong)size.Columns);
        value.Number(HeightField, (ulong)size.Rows);
        Add(ResizeField, value);
    }

    public void EchoAck(ulong clientState)
    {
        var value = new ProtocolBufferWriter();
        value.Number(EchoAckValueField, clientState);
        Add(EchoAckField, value);
    }

    /// <summary>The events of a client's diff in order, or null when it is malformed.</summary>
    public static List<UserEvent>? ParseUserEvents(ReadOnlySpan<byte> diff)
    {
        var events = new List<UserEvent>();
        var items = new ProtocolBufferReader(diff);
        while (items.Next())
        {
            var item = new ProtocolBufferReader(items.Bytes);
            while (item.Next())
            {
                UserEvent? userEvent = item.Field switch
                {
                    BytesField => ParseKeys(item.Bytes),
                    ResizeField => ParseResize(item.Bytes),
                    _ => null,
                };
                if (userEvent is null)
                {
                    return null;
                }

                events.Add(userEvent);
            }

            if (item.IsMalformed)
            {
                return null;
            }
        }

        return items.IsMalformed ? null : events;
    }

    private static KeysTyped? ParseKeys(ReadOnlySpan<byte> body)
    {
        byte[] keys = [];
        var reader = new ProtocolBufferReader(body);
        while (reader.Next())
        {
            if (reader.Field == BytesValueField)
            {
                keys = reader.Bytes.ToArray();
            }
        }

        return reader.IsMalformed ? null : new KeysTyped(keys);
    }

    private static TerminalResized? ParseResize(ReadOnlySpan<byte> body)
    {
        ulong width = 0, height = 0;
        var reader = new ProtocolBufferReader(body);
        while (reader.Next())
        {
            switch (reader.Field)
            {
                case WidthField: width = reader.Number; break;
                case HeightField: height = reader.Number; break;
            }
        }

        return reader.IsMalformed || !IsUsable(width) || !IsUsable(height)
            ? null
            : new TerminalResized(new ScreenSize((int)width, (int)height));
    }

    // Far beyond any real terminal; it bounds the screen a packet can ask for.
    private static bool IsUsable(ulong cells) => cells is >= 1 and <= 1000;

    private void Add(int field, ProtocolBufferWriter value)
    {
        var item = new ProtocolBufferWriter();
        item.Bytes(field, value.ToArray());
        _items.Bytes(ItemField, item.ToArray());
    }
}
