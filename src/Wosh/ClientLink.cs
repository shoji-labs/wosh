using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Wosh.Protocol;

namespace Wosh;

/// <summary>
/// The UDP path to the client. The client is wherever its newest genuine
/// packet came from, which is all that roaming is.
/// </summary>
internal sealed class ClientLink : IDisposable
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

    // A weak signal comes and goes; it stays weak for longer than one loss.
    private static readonly TimeSpan LossMemory = TimeSpan.FromSeconds(30);

    private readonly Socket _socket;
    private readonly PacketSeal _seal;
    private readonly FragmentAssembly _assembly = new();
    private readonly FragmentSplitter _splitter = new();
    private readonly byte[] _buffer = new byte[LargestDatagram];
    private SocketAddress _sender; // of the packet just received
    private SocketAddress _client;
    private ulong _nextExpected;
    private ulong _nextInstructionId;
    private (ushort Timestamp, long At)? _toReply;
    private bool _hasRoundTrip;
    private long? _lastLoss;

    private readonly SocketAddress _self;
    private readonly Windows.ShortWait? _shortWait;
    private int _isWoken;

    private ClientLink(Socket socket, PacketSeal seal)
    {
        _socket = socket;
        _seal = seal;
        _sender = new SocketAddress(socket.AddressFamily);
        _client = new SocketAddress(socket.AddressFamily);
        _self = OwnAddress((IPEndPoint)socket.LocalEndPoint!).Serialize();
        _shortWait = OperatingSystem.IsWindows() ? new Windows.ShortWait(Wake) : null;
    }

    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;

    /// <summary>Whether the client has been heard, and so where it is is known.</summary>
    public bool HasClient { get; private set; }

    /// <summary>When the client was last heard (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    public long LastHeard { get; private set; } = Stopwatch.GetTimestamp();

    /// <summary>The smoothed round trip; until it is measured, a slow mobile path's.</summary>
    public TimeSpan RoundTrip { get; private set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Whether packets of the client's went missing lately; those to it are then likely to as well.</summary>
    public bool LosesPackets => _lastLoss is { } at && Stopwatch.GetElapsedTime(at) < LossMemory;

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

    /// <summary>The next whole instruction from the client, waiting at most <paramref name="wait"/>; false when there is none. It is valid until the next call.</summary>
    public bool Receive(TimeSpan wait, out Instruction instruction)
    {
        if (OperatingSystem.IsWindows() && wait > TimeSpan.Zero && wait <= Windows.ShortWait.Longest)
        {
            _shortWait?.Start(wait);
        }

        while (_socket.Poll(wait, SelectMode.SelectRead))
        {
            var length = _socket.ReceiveFrom(_buffer, SocketFlags.None, _sender);
            if (_seal.TryOpen(_buffer.AsSpan(0, length), out var packet))
            {
                Heard(packet);
                if (_assembly.Add(packet.Payload, out var bytes) && Instruction.TryParse(bytes, out instruction))
                {
                    return true;
                }
            }

            wait = TimeSpan.Zero;
        }

        Volatile.Write(ref _isWoken, 0);
        instruction = default;
        return false;
    }

    /// <summary>Ends a wait in <see cref="Receive"/>, or the next one, early. For any thread.</summary>
    public void Wake()
    {
        if (Interlocked.Exchange(ref _isWoken, 1) != 0)
        {
            return;
        }

        try
        {
            _socket.SendTo([], SocketFlags.None, _self); // too short for a client's packet: it only wakes
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // Closing, or the network is changing: the wait ends by itself.
        }
    }

    public void Send(in Instruction instruction)
    {
        if (!HasClient)
        {
            return;
        }

        _splitter.Start(_nextInstructionId++, instruction);
        while (_splitter.Next(out var fragment))
        {
            try
            {
                _socket.SendTo(_seal.Seal(Now(), TakeReply(), fragment), SocketFlags.None, _client);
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
    private void Heard(Packet packet)
    {
        if (packet.Sequence < _nextExpected)
        {
            return;
        }

        LastHeard = Stopwatch.GetTimestamp();
        if (HasClient && packet.Sequence > _nextExpected)
        {
            _lastLoss = LastHeard; // the client numbers its packets one after another
        }

        _nextExpected = packet.Sequence + 1;
        if (!HasClient || !_sender.Equals(_client))
        {
            // Swapped: the old address is written over by the next packet.
            (_client, _sender, HasClient) = (_sender, _client, true);
            SessionLog.Write($"client is at {_socket.LocalEndPoint!.Create(_client)}");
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
                // TCP's smoothing (RFC 6298), which starts from the first sample.
                RoundTrip = _hasRoundTrip ? (RoundTrip * 7 + sample) / 8 : sample;
                _hasRoundTrip = true;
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

    private static IPEndPoint OwnAddress(IPEndPoint bound) =>
        bound.Address.Equals(IPAddress.Any) ? new IPEndPoint(IPAddress.Loopback, bound.Port)
        : bound.Address.Equals(IPAddress.IPv6Any) ? new IPEndPoint(IPAddress.IPv6Loopback, bound.Port)
        : bound;

    private static ushort Now()
    {
        var milliseconds = (ushort)Environment.TickCount64;
        return milliseconds == NoTimestamp ? (ushort)0 : milliseconds;
    }
}
