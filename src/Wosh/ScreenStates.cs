using System.Diagnostics;
using ShojiTty.Terminal;
using Wosh.Protocol;

namespace Wosh;

/// <summary>
/// The screens sent to the client. A diff always starts from the newest one
/// the client is known to have, so a lost packet costs nothing but time.
/// </summary>
internal sealed class ScreenStates
{
    // Enough for the packets in flight; when a client is away the oldest
    // unanswered ones go.
    private const int MostKept = 32;

    // A state's screen, none before the first, and the client state it answers.
    private readonly record struct Sent(ulong Number, ScreenSnapshot? Screen, ulong EchoAck);

    private readonly List<Sent> _sent = [new(0, null, 0)];
    private readonly List<ScreenSnapshot> _snapshots = []; // every one made, used again when no state holds it
    private readonly ScreenChanges _changes = new();
    private readonly ReusableBuffer _diff = new();

    public ulong LastEchoAck => _sent[^1].EchoAck;

    /// <summary>The newest screen sent, or null before the first.</summary>
    public ScreenSnapshot? LastScreen => _sent[^1].Screen;

    public bool IsAnswered => _sent.Count == 1;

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

    /// <summary>Brings the client to <paramref name="screen"/>, as a new state. The instruction is valid until the next.</summary>
    public Instruction Next(ScreenSnapshot? screen, ulong echoAck, ulong clientAck)
    {
        _sent.Add(new Sent(_sent[^1].Number + 1, screen, echoAck));
        if (_sent.Count > MostKept)
        {
            _sent.RemoveAt(1);
        }

        return Again(clientAck);
    }

    /// <summary>The last state once more: its packet may be lost.</summary>
    public Instruction Again(ulong clientAck) => To(_sent[^1], clientAck);

    /// <summary>Ends the session, leaving the client with <paramref name="screen"/>.</summary>
    public Instruction Last(ScreenSnapshot? screen, ulong echoAck, ulong clientAck) => To(new Sent(Instruction.Shutdown, screen, echoAck), clientAck);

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

    private Instruction To(Sent state, ulong clientAck)
    {
        LastSentAt = Stopwatch.GetTimestamp();
        var known = _sent[0];
        WriteDiff(known, state);
        return new Instruction(known.Number, state.Number, clientAck, known.Number, _diff.Written);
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
