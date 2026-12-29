using Wosh.Protocol;

namespace Wosh;

/// <summary>What carries out what the user does.</summary>
internal interface IUserEvents
{
    void Type(ReadOnlySpan<byte> keys);

    void Resize(ScreenSize size);
}

/// <summary>
/// The client's states: everything the user did up to a point. A diff may
/// start from an older state and so repeat events already carried out; those
/// are left out.
/// </summary>
internal sealed class UserStates
{
    // By state number, the count of events up to it; a byte typed and a
    // resize each count as one.
    private readonly List<(ulong Number, long Count)> _counts = [(0, 0)];
    private long _done;

    public ulong Newest => _counts[^1].Number;

    /// <summary>Gives <paramref name="target"/> the events of <paramref name="instruction"/> not seen before, in order.</summary>
    /// <returns>Whether there were any.</returns>
    public bool Take(in Instruction instruction, IUserEvents target)
    {
        var known = IndexOf(instruction.OldNumber);
        if (IndexOf(instruction.NewNumber) >= 0 || known < 0 || !UserEventReader.CanRead(instruction.Diff))
        {
            return false;
        }

        var count = _counts[known].Count;
        var before = _done;
        var events = new UserEventReader(instruction.Diff);
        while (events.Next())
        {
            var weight = events.Size is null ? events.Keys.Length : 1;
            var seen = (int)Math.Clamp(_done - count, 0, weight);
            if (seen < weight)
            {
                Give(events, seen, target);
            }

            count += weight;
        }

        _done = Math.Max(_done, count);
        Keep(instruction.NewNumber, count);
        Forget(instruction.ThrowawayNumber);
        return _done > before;
    }

    private static void Give(UserEventReader userEvent, int seen, IUserEvents target)
    {
        if (userEvent.Size is { } size)
        {
            target.Resize(size);
        }
        else
        {
            target.Type(userEvent.Keys[seen..]);
        }
    }

    private int IndexOf(ulong number)
    {
        for (var i = _counts.Count - 1; i >= 0; i--)
        {
            if (_counts[i].Number == number)
            {
                return i;
            }
        }

        return -1;
    }

    private void Keep(ulong number, long count)
    {
        var at = _counts.Count;
        while (at > 0 && _counts[at - 1].Number > number)
        {
            at--;
        }

        _counts.Insert(at, (number, count));
    }

    private void Forget(ulong before)
    {
        var old = 0;
        while (old < _counts.Count - 1 && _counts[old].Number < before)
        {
            old++;
        }

        _counts.RemoveRange(0, old);
    }
}
