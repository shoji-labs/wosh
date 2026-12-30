using System.Net;
using System.Net.Sockets;
using ShojiTty.Terminal;
using Wosh.Protocol;
using Xunit;

namespace Wosh.Tests;

/// <summary>Keys and screens over a real UDP socket, with a client made of the same parts.</summary>
public class ExchangeTests
{
    private const int Rows = 30, Columns = 100, NoHistory = 0;

    [Fact]
    public void Each_key_reaches_the_shell_and_its_output_the_client_without_allocating()
    {
        // Enough for the buffers to grow and the runtime to compile the methods; the screen scrolls many times over.
        const int warmUp = 20_000, measured = 5_000;
        using var exchange = new Exchange();
        for (var i = 0; i < warmUp; i++)
        {
            exchange.TypeOneKey(i);
        }

        exchange.ServerAllocated = 0;
        for (var i = 0; i < measured; i++)
        {
            exchange.TypeOneKey(warmUp + i);
        }

        Assert.Equal(0, exchange.ServerAllocated);
        Assert.Equal(exchange.ServerScreen, exchange.ClientScreen);
    }

    private sealed class Exchange : IDisposable, IUserEvents
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

        private readonly ClientLink _link;
        private readonly UserStates _user = new();
        private readonly ScreenStates _screens = new();
        private readonly ScreenModel _shell = new(Rows, Columns, NoHistory);

        private readonly Socket _client = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly PacketSeal _clientSeal;
        private readonly OffsetCodebook _clientCipher;
        private readonly FragmentAssembly _clientAssembly = new();
        private readonly ScreenModel _clientScreen = new(Rows, Columns, NoHistory);
        private readonly byte[] _datagram = new byte[ushort.MaxValue];
        private ulong _state;
        private ulong _known;

        public Exchange()
        {
            const int firstPort = 61001, lastPort = 61999; // beside mosh's own
            var key = PacketSeal.NewKey();
            _link = ClientLink.Open(IPAddress.Loopback, firstPort, lastPort, key)!;
            _clientSeal = new PacketSeal(key);
            _clientCipher = new OffsetCodebook(key);
            _client.Connect(IPAddress.Loopback, _link.Port);
            _client.ReceiveTimeout = (int)Patience.TotalMilliseconds;
        }

        public long ServerAllocated { get; set; }

        public string ServerScreen => _shell.FormattedWithModes();

        public string ClientScreen => _clientScreen.FormattedWithModes();

        public void TypeOneKey(int number)
        {
            const int letters = 26;
            var key = (byte)('a' + (number % letters));
            SendFromClient(key);

            var before = GC.GetAllocatedBytesForCurrentThread();
            Serve();
            ServerAllocated += GC.GetAllocatedBytesForCurrentThread() - before;

            ReceiveAtClient();
        }

        public void Type(ReadOnlySpan<byte> keys)
        {
            // What a shell does: colour and echo, and now and then a new line.
            _shell.Write("\e[3"u8);
            _shell.Write([(byte)('1' + (keys[0] % 7))]);
            _shell.Write("m"u8);
            _shell.Write(keys);
            if (keys[0] == 'z')
            {
                _shell.Write("\r\n"u8);
            }
        }

        public void Resize(ScreenSize size) => _shell.Resize(size.Rows, size.Columns);

        public void Dispose()
        {
            _link.Dispose();
            _client.Dispose();
        }

        private void Serve()
        {
            if (!_link.Receive(Patience, out var instruction))
            {
                throw new TimeoutException();
            }

            _screens.Acknowledge(instruction.AckNumber);
            _user.Take(instruction, this);
            var screen = _screens.FreeSnapshot();
            _shell.CopyTo(screen);
            _link.Send(_screens.Next(screen, _user.Newest, _user.Newest, Patience));
        }

        private void SendFromClient(byte key)
        {
            var before = _state++;
            var diff = new ReusableBuffer();
            TerminalDiff.AddOutput(diff, [key]);
            foreach (var fragment in ProtocolTests.Split(_state, new Instruction(before, _state, _known, before, diff.Written)))
            {
                _client.Send(_clientSeal.SealWith(_state, 0, 0, fragment));
            }
        }

        private void ReceiveAtClient()
        {
            const int nonceBytes = 8, timestampsBytes = 4;
            ReadOnlySpan<byte> bytes;
            byte[] plain;
            do
            {
                var length = _client.Receive(_datagram);
                var nonce = new byte[OffsetCodebook.NonceBytes];
                _datagram.AsSpan(0, nonceBytes).CopyTo(nonce.AsSpan(OffsetCodebook.NonceBytes - nonceBytes));
                plain = new byte[length - nonceBytes - OffsetCodebook.TagBytes];
                Assert.True(_clientCipher.TryOpen(nonce, _datagram.AsSpan(nonceBytes, length - nonceBytes), plain));
            }
            while (!_clientAssembly.Add(plain.AsSpan(timestampsBytes), out bytes));

            Assert.True(Instruction.TryParse(bytes, out var instruction));
            Assert.Equal(_known, instruction.OldNumber);
            _known = instruction.NewNumber;
            var items = new ProtocolBufferReader(instruction.Diff);
            while (items.Next())
            {
                var item = new ProtocolBufferReader(items.Bytes);
                while (item.Next())
                {
                    if (item.Field == TerminalDiff.BytesField)
                    {
                        var output = new ProtocolBufferReader(item.Bytes);
                        Assert.True(output.Next());
                        _clientScreen.Write(output.Bytes);
                    }
                }
            }
        }
    }
}
