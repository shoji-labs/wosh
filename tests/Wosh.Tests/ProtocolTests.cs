using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Wosh.Protocol;
using Xunit;

namespace Wosh.Tests;

public class ProtocolTests
{
    private const ulong ClientNonce = 7;

    [Fact]
    public void The_cipher_gives_the_standards_own_example()
    {
        // RFC 7253, appendix A: key 000102..0F, nonce BBAA99887766554433221101,
        // associated data and plaintext 0001020304050607.
        const int tagBits = 128;
        var key = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        var nonce = Convert.FromHexString("BBAA99887766554433221101");
        var text = Convert.FromHexString("0001020304050607");
        const string expected = "6820B3657B6F615A5725BDA0D3B4EB3A257C9AF1F8F03009";

        var cipher = new OcbBlockCipher(new AesEngine(), new AesEngine());
        cipher.Init(true, new AeadParameters(new KeyParameter(key), tagBits, nonce, text));
        var output = new byte[cipher.GetOutputSize(text.Length)];
        var written = cipher.ProcessBytes(text, 0, text.Length, output, 0);
        cipher.DoFinal(output, written);

        Assert.Equal(expected, Convert.ToHexString(output));
    }

    [Fact]
    public void Only_an_unchanged_packet_from_the_client_is_opened()
    {
        var seal = new PacketSeal(PacketSeal.NewKey());
        const ushort timestamp = 0x0102, reply = 0x0304;
        byte[] payload = [5, 6];
        byte[] plain = [1, 2, 3, 4, .. payload];
        var packet = seal.SealWith(ClientNonce, plain);

        var opened = seal.Open(packet)!;
        Assert.Equal((ClientNonce, timestamp, reply), (opened.Sequence, opened.Timestamp, opened.TimestampReply));
        Assert.Equal(payload, opened.Payload);

        Assert.Null(seal.Open(seal.Seal(timestamp, reply, payload))); // the server's own
        Assert.Null(new PacketSeal(PacketSeal.NewKey()).Open(packet)); // another key
        for (var i = 0; i < packet.Length; i++)
        {
            Assert.Null(seal.Open(packet.AsSpan(0, i)));
            var changed = (byte[])packet.Clone();
            changed[i] ^= 1;
            Assert.Null(seal.Open(changed));
        }
    }

    [Fact]
    public void Fragments_may_arrive_in_any_order()
    {
        const ulong id = 9;
        const int fragmentsWanted = 4;
        // Random, so that it does not compress into one fragment.
        var instruction = RandomNumberGenerator.GetBytes(fragmentsWanted * Fragments.ContentsBytes);
        var fragments = Fragments.Split(id, instruction);
        Assert.True(fragments.Count >= fragmentsWanted);

        var assembly = new FragmentAssembly();
        fragments.Reverse();
        Assert.All(fragments.SkipLast(1), fragment => Assert.Null(assembly.Add(fragment)));
        Assert.Equal(instruction, assembly.Add(fragments[^1]));
    }

    [Fact]
    public void A_malformed_diff_is_refused_at_every_length()
    {
        var diff = Typed("some keys");
        for (var length = 1; length < diff.Length; length++)
        {
            Assert.Null(TerminalDiff.ParseUserEvents(diff.AsSpan(0, length)));
        }
    }

    [Fact]
    public void Keys_repeated_in_a_later_diff_are_typed_once()
    {
        const ulong start = 0, first = 1, second = 2;
        var states = new UserStates();

        Assert.Equal("ab", Keys(states.Take(new Instruction(start, first, 0, 0, Typed("ab")))));
        Assert.Empty(states.Take(new Instruction(start, first, 0, 0, Typed("ab"))));
        // The client had not heard of the first: it starts from the beginning again.
        Assert.Equal("cd", Keys(states.Take(new Instruction(start, second, 0, 0, Typed("abcd")))));
        Assert.Equal(second, states.Newest);
    }

    private static byte[] Typed(string keys)
    {
        var diff = new TerminalDiff();
        diff.Output(System.Text.Encoding.UTF8.GetBytes(keys));
        return diff.ToBytes();
    }

    private static string Keys(IEnumerable<UserEvent> events) =>
        string.Concat(events.OfType<KeysTyped>().Select(typed => System.Text.Encoding.UTF8.GetString(typed.Keys)));
}
