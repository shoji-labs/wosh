using ShojiTty.Terminal;
using Xunit;

namespace Wosh.Tests;

public class ScreenStatesTests
{
    private const ulong Start = 0, First = 1, Second = 2, Third = 3, NoKeys = 0;
    private static readonly TimeSpan Patient = TimeSpan.FromHours(1), Impatient = TimeSpan.Zero;

    [Fact]
    public void A_state_just_sent_is_taken_to_have_arrived_until_its_answer_is_late()
    {
        var states = new ScreenStates();
        Assert.Equal((Start, First), Numbers(states.Next(Screen("a"), NoKeys, NoKeys, Patient)));

        var second = states.Next(Screen("ab"), NoKeys, NoKeys, Patient);
        Assert.Equal((First, Second), Numbers(second));
        Assert.Equal(Start, second.ThrowawayNumber); // the client must keep what it is known to have

        Assert.Equal((Start, Third), Numbers(states.Next(Screen("abc"), NoKeys, NoKeys, Impatient)));
        Assert.Equal((Start, Third), Numbers(states.Again(NoKeys)));

        states.Acknowledge(Second);
        Assert.Equal((Second, Third), Numbers(states.Again(NoKeys)));
    }

    [Fact]
    public void Only_a_state_that_brings_something_awaits_an_answer()
    {
        const ulong key = 5;
        var states = new ScreenStates();
        var screen = Screen("a");
        states.Next(screen, NoKeys, NoKeys, Patient);
        Assert.True(states.AwaitsAnswer);
        states.Acknowledge(First);
        Assert.False(states.AwaitsAnswer);

        states.Next(screen, NoKeys, NoKeys, Patient);
        Assert.False(states.AwaitsAnswer);
        states.Next(screen, key, NoKeys, Patient);
        Assert.True(states.AwaitsAnswer);
    }

    [Fact]
    public void A_copy_is_from_what_the_client_has_and_delays_nothing()
    {
        var states = new ScreenStates();
        states.Next(Screen("a"), NoKeys, NoKeys, Patient);
        states.Next(Screen("ab"), NoKeys, NoKeys, Patient);
        var sentAt = states.LastSentAt;

        Assert.True(states.IsScreenInDoubt);
        Assert.Equal((Start, Second), Numbers(states.Copy(NoKeys)));
        Assert.Equal(sentAt, states.LastSentAt);
        states.Acknowledge(Second);
        Assert.False(states.IsScreenInDoubt);
    }

    private static (ulong Old, ulong New) Numbers(Wosh.Protocol.Instruction instruction) => (instruction.OldNumber, instruction.NewNumber);

    private static ScreenSnapshot Screen(string text)
    {
        const int rows = 2, columns = 10, noHistory = 0;
        var model = new ScreenModel(rows, columns, noHistory);
        model.Write(System.Text.Encoding.UTF8.GetBytes(text));
        var snapshot = new ScreenSnapshot();
        model.CopyTo(snapshot);
        return snapshot;
    }
}
