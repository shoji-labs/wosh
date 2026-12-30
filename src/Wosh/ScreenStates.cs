using System.Diagnostics;
using ShojiTty.Terminal;
using Wosh.Protocol;

namespace Wosh;

/// <summary>
/// The screens sent to the client. A new one is sent as the difference from
/// the last, taken to have arrived until its answer is late; then from the
/// newest one the client is known to have, so a lost packet costs only time.
/// </summary>
internal sealed class ScreenStates
{
    // Enough for the packets in flight; when a client is away the oldest
    // unanswered ones go.
    private const int MostKept = 32;

    // Bytes, before compression: a few words typed or a line of output, a fraction of a packet.
    private const int SmallDiff = 400;

    // A state's screen, none before the first, and the client state it answers.
    private readonly record struct Sent(ulong Number, ScreenSnapshot? Screen, ulong EchoAck, long At);

    private readonly List<Sent> _sent = [new(0, null, 0, 0)];
    private readonly List<ScreenSnapshot> _snapshots = []; // every one made, used again when no state holds it
    private readonly ScreenChanges _changes = new();
    private readonly ReusableBuffer _diff = new();

    public ulong LastEchoAck => _sent[^1].EchoAck;

    /// <summary>The newest screen sent, or null before the first.</summary>
    public ScreenSnapshot? LastScreen => _sent[^1].Screen;

    /// <summary>Whether the client may still lack something of the last state. One that only acknowledges needs no answer.</summary>
    public bool AwaitsAnswer => !ReferenceEquals(_sent[^1].Screen, _sent[0].Screen) || _sent[^1].EchoAck != _sent[0].EchoAck;

    public long LastSentAt { get; private set; }

    /// <summary>The client has state <paramref name="number"/>.</summary>
    public void Acknowledge(ulong number)
    {
        for (var i = _sent.Count - 1; i > 0; i--)
        {
            if (_sent[i].Number == number)
            {
                _sent.RemoveRange(0, i);
                return;
            }
        }
    }

    /// <summary>A snapshot no state holds, to fill with the next screen.</summary>
    public ScreenSnapshot FreeSnapshot()
    {
        foreach (var snapshot in _snapshots)
        {
            if (!IsHeld(snapshot))
            {
                return snapshot;
            }
        }

        var made = new ScreenSnapshot();
        _snapshots.Add(made);
        return made;
    }

    /// <summary>
    /// Brings the client to <paramref name="screen"/>, as a new state. An
    /// answer is late after <paramref name="patience"/>. The instruction is
    /// valid until the next.
    /// </summary>
    public Instruction Next(ScreenSnapshot? screen, ulong echoAck, ulong clientAck, TimeSpan patience)
    {
        var isLate = _sent.Count > 1 && Stopwatch.GetElapsedTime(_sent[1].At) >= patience;
        var from = isLate ? _sent[0] : _sent[^1];
        _sent.Add(new Sent(_sent[^1].Number + 1, screen, echoAck, Stopwatch.GetTimestamp()));
        if (_sent.Count > MostKept)
        {
            _sent.RemoveAt(1);
        }

        return To(from, _sent[^1], clientAck);
    }

    /// <summary>Whether what was last sent is so little that sending more of it burdens no path.</summary>
    public bool IsLastSmall => _diff.Length <= SmallDiff;

    /// <summary>Whether the client may still lack the last screen.</summary>
    public bool IsScreenInDoubt => !ReferenceEquals(_sent[^1].Screen, _sent[0].Screen);

    /// <summary>The last state once more, from what the client is known to have: a packet may be lost.</summary>
    public Instruction Again(ulong clientAck) => To(_sent[0], _sent[^1], clientAck);

    /// <summary>As <see cref="Again"/>, but what is due after the last sending stays due when it was.</summary>
    public Instruction Copy(ulong clientAck)
    {
        var sentAt = LastSentAt;
        var copy = Again(clientAck);
        LastSentAt = sentAt;
        return copy;
    }

    /// <summary>Ends the session, leaving the client with <paramref name="screen"/>.</summary>
    public Instruction Last(ScreenSnapshot? screen, ulong echoAck, ulong clientAck) => To(_sent[0], new Sent(Instruction.Shutdown, screen, echoAck, 0), clientAck);

    private bool IsHeld(ScreenSnapshot snapshot)
    {
        foreach (var sent in _sent)
        {
            if (ReferenceEquals(sent.Screen, snapshot))
            {
                return true;
            }
        }

        return false;
    }

    private Instruction To(Sent from, Sent state, ulong clientAck)
    {
        LastSentAt = Stopwatch.GetTimestamp();
        WriteDiff(from, state);
        return new Instruction(from.Number, state.Number, clientAck, _sent[0].Number, _diff.Written);
    }

    private void WriteDiff(Sent from, Sent to)
    {
        _diff.Clear();
        if (to.EchoAck != from.EchoAck)
        {
            TerminalDiff.AddEchoAck(_diff, to.EchoAck);
        }

        if (to.Screen is not { } screen)
        {
            return;
        }

        if (screen.Rows != from.Screen?.Rows || screen.Columns != from.Screen.Columns)
        {
            TerminalDiff.AddResize(_diff, new ScreenSize(screen.Columns, screen.Rows));
        }

        var output = _changes.Between(from.Screen, screen).Span;
        if (!output.IsEmpty)
        {
            TerminalDiff.AddOutput(_diff, output);
        }
    }
}
