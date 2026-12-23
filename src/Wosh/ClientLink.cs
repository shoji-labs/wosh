using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Wosh.Protocol;

namespace Wosh;

/// <summary>
/// The UDP path to the client. The client is wherever its newest genuine
/// packet came from, which is all that roaming is.
/// </summary>
public sealed class ClientLink : IDisposable
{
    private const ushort NoTimestamp = ushort.MaxValue;
    private const int LargestDatagram = 65535;

    // Windows reports an unreachable client by failing the next receive
    // unless this control code (winsock2.h) turns that off. A client that
    // is away is normal here.
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    // A reply later than this says nothing about the path any more.
    private static readonly TimeSpan OldestUsefulReply = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestRoundTrip = TimeSpan.FromSeconds(5);

    private readonly Socket _socket;
    private readonly PacketSeal _seal;
    private readonly FragmentAssembly _assembly = new();
    private readonly byte[] _buffer = new byte[LargestDatagram];
    private ulong _nextExpected;
    private ulong _nextInstructionId;
    private (ushort Timestamp, long At)? _toReply;

    private ClientLink(Socket socket, PacketSeal seal)
    {
        _socket = socket;
        _seal = seal;
    }

    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;

    /// <summary>Where the client is; null until it has been heard.</summary>
    public EndPoint? Client { get; private set; }

    /// <summary>When the client was last heard (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    public long LastHeard { get; private set; } = Stopwatch.GetTimestamp();

    /// <summary>The smoothed round trip; the starting value is a slow mobile path's.</summary>
    public TimeSpan RoundTrip { get; private set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>A link on the first free port of the range, or null when all are taken.</summary>
    public static ClientLink? Open(IPAddress address, int firstPort, int lastPort, byte[] key)
    {
        for (var port = firstPort; port <= lastPort; port++)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(address, port));
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                socket.Dispose(); // taken, or reserved by Windows; asking first would race with other programs
                continue;
            }

            if (OperatingSystem.IsWindows())
            {
                socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            }

            return new ClientLink(socket, new PacketSeal(key));
        }

        return null;
    }

    /// <summary>The next whole instruction from the client, waiting at most <paramref name="wait"/>; null when there is none.</summary>
    public Instruction? Receive(TimeSpan wait)
    {
        while (_socket.Poll(wait, SelectMode.SelectRead))
        {
            EndPoint sender = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
            var length = _socket.ReceiveFrom(_buffer, ref sender);
            if (_seal.Open(_buffer.AsSpan(0, length)) is { } packet)
            {
                Heard(packet, sender);
                if (_assembly.Add(packet.Payload) is { } bytes && Instruction.Parse(bytes) is { } instruction)
                {
                    return instruction;
                }
            }

            wait = TimeSpan.Zero;
        }

        return null;
    }

    public void Send(Instruction instruction)
    {
        if (Client is not { } client)
        {
            return;
        }

        foreach (var fragment in Fragments.Split(_nextInstructionId++, instruction.ToBytes()))
        {
            try
            {
                _socket.SendTo(_seal.Seal(Now(), TakeReply(), fragment), client);
            }
            catch (SocketException error)
            {
                SessionLog.Write($"send failed: {error.SocketErrorCode}"); // no route just now; it is sent again
                return;
            }
        }
    }

    public void Dispose() => _socket.Dispose();

    // Only a packet newer than every other may move the client: a recorded
    // one sent again from elsewhere must not.
    private void Heard(Packet packet, EndPoint sender)
    {
        if (packet.Sequence < _nextExpected)
        {
            return;
        }

        _nextExpected = packet.Sequence + 1;
        LastHeard = Stopwatch.GetTimestamp();
        if (!sender.Equals(Client))
        {
            SessionLog.Write($"client is at {sender}");
            Client = sender;
        }

        if (packet.Timestamp != NoTimestamp)
        {
            _toReply = (packet.Timestamp, LastHeard);
        }

        if (packet.TimestampReply != NoTimestamp)
        {
            var sample = TimeSpan.FromMilliseconds((ushort)(Now() - packet.TimestampReply));
            if (sample < LongestRoundTrip)
            {
                RoundTrip = (RoundTrip * 7 + sample) / 8; // TCP's smoothing (RFC 6298)
            }
        }
    }

    // The client's timestamp moved on by the time it was held here, so that
    // the delay is not taken for the path's.
    private ushort TakeReply()
    {
        if (_toReply is not { } reply)
        {
            return NoTimestamp;
        }

        _toReply = null;
        var held = Stopwatch.GetElapsedTime(reply.At);
        return held > OldestUsefulReply ? NoTimestamp : (ushort)(reply.Timestamp + (int)held.TotalMilliseconds);
    }

    private static ushort Now()
    {
        var milliseconds = (ushort)Environment.TickCount64;
        return milliseconds == NoTimestamp ? (ushort)0 : milliseconds;
    }
}
