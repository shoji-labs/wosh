using System.Security.Cryptography;
using System.Text;
using Wosh.Protocol;
using Xunit;

namespace Wosh.Tests;

public class ProtocolTests
{
    private const ulong ClientNonce = 7;

    [Fact]
    public void Only_an_unchanged_packet_from_the_client_is_opened()
    {
        const ushort timestamp = 0x0102, reply = 0x0304;
        byte[] payload = [5, 6];
        var seal = new PacketSeal(PacketSeal.NewKey());
        var packet = seal.SealWith(ClientNonce, timestamp, reply, payload).ToArray();

        Assert.True(seal.TryOpen(packet, out var opened));
        Assert.Equal((ClientNonce, timestamp, reply), (opened.Sequence, opened.Timestamp, opened.TimestampReply));
        Assert.Equal(payload, opened.Payload.ToArray());

        Assert.False(seal.TryOpen(seal.Seal(timestamp, reply, payload), out _)); // the server's own
        Assert.False(new PacketSeal(PacketSeal.NewKey()).TryOpen(packet, out _)); // another key
        for (var i = 0; i < packet.Length; i++)
        {
            Assert.False(seal.TryOpen(packet.AsSpan(0, i), out _));
            var changed = (byte[])packet.Clone();
            changed[i] ^= 1;
            Assert.False(seal.TryOpen(changed, out _));
        }
    }

    [Fact]
    public void Fragments_may_arrive_in_any_order_and_twice()
    {
        const ulong id = 9, oldNumber = 1, newNumber = 2, ack = 3, throwaway = 1;
        const int fragmentsWanted = 4;
        // Random, so that it does not compress into one fragment.
        var diff = RandomNumberGenerator.GetBytes(fragmentsWanted * FragmentSplitter.ContentsBytes);
        var fragments = Split(id, new Instruction(oldNumber, newNumber, ack, throwaway, diff));
        Assert.True(fragments.Count >= fragmentsWanted);

        var assembly = new FragmentAssembly();
        fragments.Reverse();
        foreach (var fragment in fragments.SkipLast(1))
        {
            Assert.False(assembly.Add(fragment, out _));
            Assert.False(assembly.Add(fragment, out _));
        }

        Assert.True(assembly.Add(fragments[^1], out var bytes));
        Assert.True(Instruction.TryParse(bytes, out var whole));
        Assert.Equal((oldNumber, newNumber, ack, throwaway), (whole.OldNumber, whole.NewNumber, whole.AckNumber, whole.ThrowawayNumber));
        Assert.Equal(diff, whole.Diff.ToArray());
    }

    [Fact]
    public void A_malformed_diff_is_refused_at_every_length()
    {
        var diff = Typed("some keys");
        Assert.True(UserEventReader.CanRead(diff));
        for (var length = 1; length < diff.Length; length++)
        {
            Assert.False(UserEventReader.CanRead(diff.AsSpan(0, length)));
        }
    }

    [Fact]
    public void Keys_repeated_in_a_later_diff_are_typed_once()
    {
        const ulong start = 0, first = 1, second = 2;
        var states = new UserStates();
        var shell = new RecordedEvents();

        Assert.True(states.Take(new Instruction(start, first, 0, 0, Typed("ab")), shell));
        Assert.False(states.Take(new Instruction(start, first, 0, 0, Typed("ab")), shell));
        Assert.Equal("ab", shell.Text);
        // The client had not heard of the first: it starts from the beginning again.
        Assert.True(states.Take(new Instruction(start, second, 0, 0, Typed("abcd")), shell));
        Assert.Equal("abcd", shell.Text);
        Assert.Equal(second, states.Newest);
    }

    [Fact]
    public void Keys_and_sizes_are_carried_out_in_order()
    {
        const ulong start = 0, first = 1;
        const int columns = 100, rows = 30;
        var diff = new ReusableBuffer();
        TerminalDiff.AddOutput(diff, "a"u8);
        TerminalDiff.AddResize(diff, new ScreenSize(columns, rows));
        TerminalDiff.AddOutput(diff, "b"u8);

        var shell = new RecordedEvents();
        Assert.True(new UserStates().Take(new Instruction(start, first, 0, 0, diff.Written), shell));
        Assert.Equal($"a[{columns}x{rows}]b", shell.Text);
    }

    internal static byte[] Typed(string keys)
    {
        var diff = new ReusableBuffer();
        TerminalDiff.AddOutput(diff, Encoding.UTF8.GetBytes(keys));
        return diff.Written.ToArray();
    }

    internal static List<byte[]> Split(ulong id, in Instruction instruction)
    {
        var fragments = new List<byte[]>();
        var splitter = new FragmentSplitter();
        splitter.Start(id, instruction);
        while (splitter.Next(out var fragment))
        {
            fragments.Add(fragment.ToArray());
        }

        return fragments;
    }

    private sealed class RecordedEvents : IUserEvents
    {
        public string Text { get; private set; } = "";

        public void Type(ReadOnlySpan<byte> keys) => Text += Encoding.UTF8.GetString(keys);

        public void Resize(ScreenSize size) => Text += $"[{size.Columns}x{size.Rows}]";
    }
}
