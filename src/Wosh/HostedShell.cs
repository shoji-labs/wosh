using ShojiTty.Pty;
using ShojiTty.Terminal;
using Wosh.Protocol;

namespace Wosh;

/// <summary>The user's shell in a pseudo console, and the screen it draws (ShojiTty's).</summary>
internal sealed class HostedShell : IDisposable
{
    // mosh clients keep no scrollback of the server's, so none is kept here.
    private const int NoHistory = 0;

    private readonly Lock _lock = new();
    private readonly PseudoConsole _console;
    private readonly ScreenModel _screen;
    private readonly Task _reading;
    private readonly Task<int> _exit;
    private readonly Action _changed;
    private long _version;

    /// <param name="changed">Called, on any thread, when the shell wrote something or ended.</param>
    public HostedShell(IReadOnlyList<string> command, ScreenSize size, Action changed)
    {
        _changed = changed;
        _screen = new ScreenModel(size.Rows, size.Columns, NoHistory);
        _console = PseudoConsole.Start(new PtyStartInfo(command[0], [.. command.Skip(1)])
        {
            Columns = size.Columns,
            Rows = size.Rows,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment = ShellEnvironment(),
        });
        _reading = Task.Factory.StartNew(ReadOutput, TaskCreationOptions.LongRunning);
        _exit = _console.WaitForExitAsync();
        _exit.ContinueWith(OnExit, TaskScheduler.Default);
    }


    public bool HasExited => _exit.IsCompleted;

    /// <summary>Changes whenever the screen may have.</summary>
    public long Version => Interlocked.Read(ref _version);

    public void Type(ReadOnlySpan<byte> keys)
    {
        if (!HasExited)
        {
            _console.Input.Write(keys);
            _console.Input.Flush();
        }
    }

    public void Resize(ScreenSize size)
    {
        lock (_lock)
        {
            if ((size.Rows, size.Columns) == (_screen.Rows, _screen.Columns))
            {
                return;
            }

            _screen.Resize(size.Rows, size.Columns);
        }

        _console.Resize(size.Columns, size.Rows);
        Interlocked.Increment(ref _version);
    }

    public void CopyTo(ScreenSnapshot snapshot)
    {
        lock (_lock)
        {
            _screen.CopyTo(snapshot);
        }
    }

    public void Dispose()
    {
        _console.Dispose();
        _reading.Wait(TimeSpan.FromSeconds(1));
    }

    private static Dictionary<string, string?> ShellEnvironment()
    {
        var changes = OperatingSystem.IsWindows() ? new Dictionary<string, string?>(Windows.LoginEnvironment.Changes()) : [];
        changes["TERM"] = "xterm-256color";
        return changes;
    }

    private void OnExit(Task<int> exit) => _changed();

    private void ReadOutput()
    {
        var buffer = new byte[16 * 1024];
        int length;
        while ((length = _console.Output.Read(buffer)) > 0)
        {
            lock (_lock)
            {
                _screen.Write(buffer.AsSpan(0, length));
            }

            Interlocked.Increment(ref _version);
            _changed();
        }
    }
}
