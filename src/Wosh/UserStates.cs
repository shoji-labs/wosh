using Wosh.Protocol;

namespace Wosh;

/// <summary>
/// The client's states: everything the user did up to a point. A diff may
/// start from an older state and so repeat events already carried out; those
/// are left out.
/// </summary>
public sealed class UserStates
{
    // State number to the count of events up to it; a byte typed and a resize
    // each count as one.
    private readonly SortedDictionary<ulong, long> _counts = new() { [0] = 0 };
    private long _done;

    public ulong Newest => _counts.Keys.Last();

    /// <summary>The events of <paramref name="instruction"/> not seen before, in order.</summary>
    public List<UserEvent> Take(Instruction instruction)
    {
        var fresh = new List<UserEvent>();
        if (_counts.ContainsKey(instruction.NewNumber)
            || !_counts.TryGetValue(instruction.OldNumber, out var count)
            || TerminalDiff.ParseUserEvents(instruction.Diff) is not { } events)
        {
            return fresh;
        }

        foreach (var userEvent in events)
        {
            var weight = userEvent is KeysTyped typed ? typed.Keys.Length : 1;
            var seen = (int)Math.Clamp(_done - count, 0, weight);
            if (seen < weight)
            {
                fresh.Add(userEvent is KeysTyped keys ? new KeysTyped(keys.Keys[seen..]) : userEvent);
            }

            count += weight;
        }

        _done = Math.Max(_done, count);
        _counts[instruction.NewNumber] = count;
        foreach (var old in _counts.Keys.TakeWhile(number => number < instruction.ThrowawayNumber && number != Newest).ToList())
        {
            _counts.Remove(old);
        }

        return fresh;
    }
}
