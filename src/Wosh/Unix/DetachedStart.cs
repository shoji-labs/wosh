using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Wosh.Unix;

[UnsupportedOSPlatform("windows")]
internal static partial class DetachedStart
{
    public static void Start(string program, IReadOnlyList<string> arguments)
    {
        // Redirected, so that the server does not hold the SSH session's own streams.
        var start = new ProcessStartInfo(program, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start);
    }

    /// <summary>A session of its own has no terminal, so none can hang it up.</summary>
    public static void LeaveTerminal() => _ = SetSid();

    [LibraryImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static partial int SetSid();
}
