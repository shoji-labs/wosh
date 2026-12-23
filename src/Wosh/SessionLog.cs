namespace Wosh;

/// <summary>What the detached server did, in the file <c>WOSH_LOG</c> names, if any. Never keys, output or the session key.</summary>
internal static class SessionLog
{
    private static readonly string? Path = Environment.GetEnvironmentVariable("WOSH_LOG");

    public static void Write(string line)
    {
        if (!string.IsNullOrEmpty(Path))
        {
            File.AppendAllText(Path, $"{DateTime.Now:HH:mm:ss.fff} [{Environment.ProcessId}] {line}{Environment.NewLine}");
        }
    }
}
