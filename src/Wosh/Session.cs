using System.Diagnostics;
using ShojiTty.Terminal;
using Wosh.Protocol;

namespace Wosh;

/// <summary>One client's session, from its first packet until the shell or the client ends it.</summary>
internal sealed class Session(ClientLink link, IReadOnlyList<string> command) : IDisposable, IUserEvents
{
    // The longest the session sleeps with nothing due.
    private static readonly TimeSpan LongestSleep = TimeSpan.FromSeconds(1);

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

    // Output often comes in pieces: the first waits this long for the rest.
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(2);

    // The answer to a key follows the last frame sooner than other output.
    private static readonly TimeSpan AnswerTime = TimeSpan.FromMilliseconds(500);

    // On a path that loses packets a second copy goes this long after the
    // first: losses come in bursts.
    private static readonly TimeSpan CopyDelay = TimeSpan.FromMilliseconds(15);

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
    private long _typedAt;
    private long? _copyOwedSince;
    private long? _newsSince;
    private long? _ackOwedSince;

    public void Run()
    {
        while (true)
        {
            for (var wait = TimeUntilDue(); link.Receive(wait, out var instruction); wait = TimeSpan.Zero)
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
            _shell = new HostedShell(command, size, link.Wake);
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
        if (!instruction.Diff.IsEmpty)
        {
            // An empty one only acknowledges: to answer it would never end.
            _ackOwedSince ??= Stopwatch.GetTimestamp();
        }

        if (_user.Take(instruction, this))
        {
            _typedAt = Stopwatch.GetTimestamp();
            _typed.Enqueue((instruction.NewNumber, _typedAt));
        }
    }

    private void SendWhatIsDue(TimeSpan unheard)
    {
        if (!link.HasClient || _shell is null)
        {
            return;
        }

        while (_typed.TryPeek(out var typed) && Remaining(AckDelay, typed.At) <= TimeSpan.Zero)
        {
            _echoAck = _typed.Dequeue().State;
        }

        if (_shell.Version != _drawnVersion)
        {
            _newsSince ??= Stopwatch.GetTimestamp();
        }

        var isHere = unheard < PresumedAway;
        if (TimeUntilUpdate(isHere) <= TimeSpan.Zero)
        {
            link.Send(_screens.Next(CurrentScreen(), _echoAck, _user.Newest, Patience()));
            (_newsSince, _ackOwedSince) = (null, null);
            _copyOwedSince = link.LosesPackets && _screens.IsLastSmall ? Stopwatch.GetTimestamp() : null;
        }
        else if (TimeUntilCopy() <= TimeSpan.Zero)
        {
            _copyOwedSince = null;
            if (_screens.IsScreenInDoubt)
            {
                link.Send(_screens.Copy(_user.Newest));
            }
        }
        else if (TimeUntilRetry(isHere) <= TimeSpan.Zero)
        {
            link.Send(_screens.Again(_user.Newest));
        }
    }

    // How long nothing needs doing unless a packet or output comes.
    private TimeSpan TimeUntilDue()
    {
        if (!link.HasClient || _shell is null)
        {
            return LongestSleep;
        }

        var isHere = Stopwatch.GetElapsedTime(link.LastHeard) < PresumedAway;
        var due = Shorter(TimeUntilCopy(), Shorter(TimeUntilUpdate(isHere), TimeUntilRetry(isHere)));
        if (_typed.TryPeek(out var typed))
        {
            due = Shorter(due, Remaining(AckDelay, typed.At));
        }

        return Clamp(due, TimeSpan.Zero, LongestSleep);
    }

    private TimeSpan TimeUntilUpdate(bool isHere)
    {
        var heartbeat = Remaining(Heartbeat, _screens.LastSentAt);
        if (!isHere)
        {
            return heartbeat;
        }

        var news = _echoAck != _screens.LastEchoAck ? TimeSpan.Zero
            : _newsSince is { } since ? Remaining(SettleTime, since)
            : TimeSpan.MaxValue;
        var acknowledgement = _ackOwedSince is { } owed ? Remaining(AckDelay, owed) : TimeSpan.MaxValue;
        return Shorter(heartbeat, Longer(Shorter(news, acknowledgement), Remaining(FrameInterval(), _screens.LastSentAt)));
    }

    private TimeSpan TimeUntilRetry(bool isHere) =>
        isHere && _screens.AwaitsAnswer ? Remaining(RetryInterval(), _screens.LastSentAt) : TimeSpan.MaxValue;

    private TimeSpan TimeUntilCopy() => _copyOwedSince is { } since ? Remaining(CopyDelay, since) : TimeSpan.MaxValue;

    private TimeSpan FrameInterval() =>
        Stopwatch.GetElapsedTime(_typedAt) < AnswerTime && _screens.IsLastSmall
            ? ShortestInterval
            : Clamp(link.RoundTrip / 2, ShortestInterval, LongestInterval);

    // How long a screen sent is taken to have arrived. Where packets get lost,
    // not at all: each one then makes up for those lost before it.
    private TimeSpan Patience() => link.LosesPackets ? TimeSpan.Zero : RetryInterval();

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
            link.Send(_screens.Next(_screens.LastScreen, _screens.LastEchoAck, Instruction.Shutdown, TimeSpan.Zero));
            Thread.Sleep(ShortestInterval);
        }
    }

    private static TimeSpan Remaining(TimeSpan interval, long since) => interval - Stopwatch.GetElapsedTime(since);

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Clamp(TimeSpan value, TimeSpan least, TimeSpan most) =>
        value < least ? least : value > most ? most : value;
}
