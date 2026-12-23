using ShojiTty.Pty;
using ShojiTty.Terminal;
using Wosh.Protocol;

namespace Wosh;

/// <summary>The user's shell in a pseudo console, and the screen it draws (ShojiTty's).</summary>
public sealed class HostedShell : IDisposable
{
    // mosh clients keep no scrollback of the server's, so none is kept here.
    private const int NoHistory = 0;

    private readonly Lock _lock = new();
    private readonly PseudoConsole _console;
    private readonly ScreenModel _screen;
    private readonly Task _reading;
    private readonly Task<int> _exit;
    private long _version;

    public HostedShell(IReadOnlyList<string> command, ScreenSize size)
    {
        Size = size;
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
    }

    public ScreenSize Size { get; private set; }

    public bool HasExited => _exit.IsCompleted;

    /// <summary>Changes whenever the screen may have.</summary>
    public long Version => Interlocked.Read(ref _version);

    public void Type(byte[] keys)
    {
        if (!HasExited)
        {
            _console.Input.Write(keys);
            _console.Input.Flush();
        }
    }

    public void Resize(ScreenSize size)
    {
        if (size == Size)
        {
            return;
        }

        lock (_lock)
        {
            Size = size;
            _screen.Resize(size.Rows, size.Columns);
        }

        _console.Resize(size.Columns, size.Rows);
        Interlocked.Increment(ref _version);
    }

    public string DrawScreen()
    {
        lock (_lock)
        {
            return ScreenDrawing.Of(_screen);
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
        }
    }
}
