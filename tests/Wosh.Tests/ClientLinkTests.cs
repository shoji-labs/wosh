using System.Net;
using System.Net.Sockets;
using Wosh.Protocol;
using Xunit;

namespace Wosh.Tests;

public class ClientLinkTests
{
    [Fact]
    public void A_gap_in_the_clients_packets_says_that_the_path_loses_some()
    {
        const int firstPort = 61001, lastPort = 61999; // beside mosh's own
        var patience = TimeSpan.FromSeconds(5);
        var key = PacketSeal.NewKey();
        using var link = ClientLink.Open(IPAddress.Loopback, firstPort, lastPort, key)!;
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var seal = new PacketSeal(key);
        client.Connect(IPAddress.Loopback, link.Port);

        const ulong first = 5; // where the server came in does not matter
        Assert.False(LosesPacketsAfter(first));
        Assert.False(LosesPacketsAfter(first + 1));
        Assert.True(LosesPacketsAfter(first + 3));

        bool LosesPacketsAfter(ulong sequence)
        {
            var typed = ProtocolTests.Split(sequence, new Instruction(sequence - 1, sequence, 0, 0, ProtocolTests.Typed("a")));
            client.Send(seal.SealWith(sequence, 0, 0, typed[0]));
            Assert.True(link.Receive(patience, out _));
            return link.LosesPackets;
        }
    }
}
