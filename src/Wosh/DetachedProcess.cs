namespace Wosh;

/// <summary>A process that outlives the SSH connection it was started from.</summary>
internal static class DetachedProcess
{
    public static void Start(string program, IReadOnlyList<string> arguments)
    {
        if (OperatingSystem.IsWindows())
        {
            Windows.DetachedStart.Start(program, arguments);
        }
        else
        {
            Unix.DetachedStart.Start(program, arguments);
        }
    }

    /// <summary>Called by the started process, for what only it can do.</summary>
    public static void LeaveTerminal()
    {
        if (!OperatingSystem.IsWindows())
        {
            Unix.DetachedStart.LeaveTerminal();
        }
    }
}
