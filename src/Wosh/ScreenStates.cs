using System.Diagnostics;
using System.Text;
using Wosh.Protocol;

namespace Wosh;

/// <summary>The screen at a moment: escape sequences that draw it over anything, and the client state it answers.</summary>
public sealed record ScreenFrame(ScreenSize Size, string Contents, ulong EchoAck);

/// <summary>
/// The screens sent to the client. A diff always starts from the newest one
/// the client is known to have, so a lost packet costs nothing but time.
/// </summary>
public sealed class ScreenStates
{
    // Enough for the packets in flight; when a client is away the oldest
    // unanswered ones go.
    private const int MostKept = 32;

    private sealed record Sent(ulong Number, ScreenFrame Frame);

    private readonly List<Sent> _sent = [new(0, new ScreenFrame(default, string.Empty, 0))];

    public ScreenFrame LastSent => _sent[^1].Frame;

    public bool IsAnswered => _sent.Count == 1;

    public long LastSentAt { get; private set; }

    /// <summary>The client has state <paramref name="number"/>.</summary>
    public void Acknowledge(ulong number)
    {
        var index = _sent.FindIndex(sent => sent.Number == number);
        if (index > 0)
        {
            _sent.RemoveRange(0, index);
        }
    }

    /// <summary>Brings the client to <paramref name="frame"/>, as a new state.</summary>
    public Instruction Next(ScreenFrame frame, ulong clientAck)
    {
        _sent.Add(new Sent(_sent[^1].Number + 1, frame));
        if (_sent.Count > MostKept)
        {
            _sent.RemoveAt(1);
        }

        return Again(clientAck);
    }

    /// <summary>The last state once more: its packet may be lost.</summary>
    public Instruction Again(ulong clientAck) => To(_sent[^1].Number, _sent[^1].Frame, clientAck);

    /// <summary>Ends the session, leaving the client with <paramref name="frame"/>.</summary>
    public Instruction Last(ScreenFrame frame, ulong clientAck) => To(Instruction.Shutdown, frame, clientAck);

    private Instruction To(ulong number, ScreenFrame frame, ulong clientAck)
    {
        LastSentAt = Stopwatch.GetTimestamp();
        var known = _sent[0];
        return new Instruction(known.Number, number, clientAck, known.Number, Diff(known.Frame, frame));
    }

    private static byte[] Diff(ScreenFrame from, ScreenFrame to)
    {
        var diff = new TerminalDiff();
        if (to.EchoAck != from.EchoAck)
        {
            diff.EchoAck(to.EchoAck);
        }

        if (to.Size != from.Size)
        {
            diff.Resize(to.Size);
        }

        if (to.Size != from.Size || to.Contents != from.Contents)
        {
            diff.Output(Encoding.UTF8.GetBytes(to.Contents));
        }

        return diff.ToBytes();
    }
}
