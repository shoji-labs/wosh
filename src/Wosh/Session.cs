using System.Diagnostics;
using ShojiTty.Terminal;
using Wosh.Protocol;

namespace Wosh;

/// <summary>One client's session, from its first packet until the shell or the client ends it.</summary>
internal sealed class Session(ClientLink link, IReadOnlyList<string> command) : IDisposable, IUserEvents
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);

    // A client that never connects: its SSH login failed or it gave up.
    private static readonly TimeSpan FirstContactLimit = TimeSpan.FromSeconds(60);

    // A phone may be away for a night; a forgotten session should not stay for ever.
    private static readonly TimeSpan AbsenceLimit = TimeSpan.FromHours(24);

    // After this long unheard, only heartbeats are sent.
    private static readonly TimeSpan PresumedAway = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(3);

    // Frames follow each other no faster than this, and no slower than that.
    private static readonly TimeSpan ShortestInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan LongestInterval = TimeSpan.FromMilliseconds(250);

    // Input waits this long for the shell's output to carry its acknowledgement.
    private static readonly TimeSpan AckDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan ShortestRetry = TimeSpan.FromMilliseconds(100);

    // The end is said this often, this many times, until the client answers.
    private static readonly TimeSpan FarewellInterval = TimeSpan.FromMilliseconds(100);
    private const int Farewells = 20;

    private readonly UserStates _user = new();
    private readonly ScreenStates _screens = new();
    private readonly Queue<(ulong State, long At)> _typed = [];
    private HostedShell? _shell;
    private long _drawnVersion = -1;
    private ulong _echoAck;
    private long? _ackOwedSince;

    public void Run()
    {
        while (true)
        {
            for (var wait = Tick; link.Receive(wait, out var instruction); wait = TimeSpan.Zero)
            {
                if (instruction.NewNumber == Instruction.Shutdown)
                {
                    SessionLog.Write("the client ended the session");
                    AnswerFarewell();
                    return;
                }

                Accept(instruction);
            }

            if (_shell is { HasExited: true })
            {
                SessionLog.Write("the shell ended");
                SayFarewell();
                return;
            }

            var unheard = Stopwatch.GetElapsedTime(link.LastHeard);
            if (unheard > (!link.HasClient ? FirstContactLimit : AbsenceLimit))
            {
                SessionLog.Write("no client");
                return;
            }

            SendWhatIsDue(unheard);
        }
    }

    public void Dispose() => _shell?.Dispose();

    void IUserEvents.Type(ReadOnlySpan<byte> keys) => _shell?.Type(keys);

    void IUserEvents.Resize(ScreenSize size)
    {
        if (_shell is null)
        {
            // The first size the client tells is the one to start with.
            _shell = new HostedShell(command, size);
            SessionLog.Write($"started {command[0]} at {size}");
        }
        else
        {
            _shell.Resize(size);
        }
    }

    private void Accept(in Instruction instruction)
    {
        _screens.Acknowledge(instruction.AckNumber);
        _ackOwedSince ??= Stopwatch.GetTimestamp();
        if (_user.Take(instruction, this))
        {
            _typed.Enqueue((instruction.NewNumber, Stopwatch.GetTimestamp()));
        }
    }

    private void SendWhatIsDue(TimeSpan unheard)
    {
        if (!link.HasClient || _shell is null)
        {
            return;
        }

        while (_typed.TryPeek(out var typed) && Stopwatch.GetElapsedTime(typed.At) >= AckDelay)
        {
            _echoAck = _typed.Dequeue().State;
        }

        var sinceSent = Stopwatch.GetElapsedTime(_screens.LastSentAt);
        var isHere = unheard < PresumedAway;
        var hasNews = _shell.Version != _drawnVersion || _echoAck != _screens.LastEchoAck;
        var owesAck = _ackOwedSince is { } since && Stopwatch.GetElapsedTime(since) >= AckDelay;
        if ((isHere && (hasNews || owesAck) && sinceSent >= FrameInterval()) || sinceSent >= Heartbeat)
        {
            link.Send(_screens.Next(CurrentScreen(), _echoAck, _user.Newest));
            _ackOwedSince = null;
        }
        else if (isHere && !_screens.IsAnswered && sinceSent >= RetryInterval())
        {
            link.Send(_screens.Again(_user.Newest));
        }
    }

    private TimeSpan FrameInterval() => Clamp(link.RoundTrip / 2, ShortestInterval, LongestInterval);

    private TimeSpan RetryInterval() => Clamp(link.RoundTrip * 2, ShortestRetry, TimeSpan.FromSeconds(1));

    private ScreenSnapshot CurrentScreen()
    {
        // Read first: output that comes while copying is then sent again, not missed.
        var version = _shell!.Version;
        if (version == _drawnVersion && _screens.LastScreen is { } last)
        {
            return last;
        }

        _drawnVersion = version;
        var screen = _screens.FreeSnapshot();
        _shell.CopyTo(screen);
        return screen;
    }

    // The shell is gone: the client shows its last screen and leaves.
    private void SayFarewell()
    {
        for (var attempt = 0; attempt < Farewells; attempt++)
        {
            link.Send(_screens.Last(CurrentScreen(), _echoAck, _user.Newest));
            if (link.Receive(FarewellInterval, out var answer))
            {
                if (answer.AckNumber == Instruction.Shutdown)
                {
                    return;
                }

                _screens.Acknowledge(answer.AckNumber);
            }
        }
    }

    // Repeated, because the client waits for it and one packet may be lost.
    private void AnswerFarewell()
    {
        const int times = 3;
        for (var i = 0; i < times; i++)
        {
            link.Send(_screens.Next(_screens.LastScreen, _screens.LastEchoAck, Instruction.Shutdown));
            Thread.Sleep(ShortestInterval);
        }
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan least, TimeSpan most) =>
        value < least ? least : value > most ? most : value;
}
