using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Wosh.Windows;

[SupportedOSPlatform("windows")]
internal static unsafe partial class DetachedStart
{
    // No console, so closing the SSH session's console does not reach it.
    private const uint DetachedProcess = 0x00000008;

    // sshd ends what is in its connection's job; the server must not be.
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const int ErrorAccessDenied = 5;

    public static void Start(string program, IReadOnlyList<string> arguments)
    {
        var commandLine = CommandLine([program, .. arguments]);
        var error = Create(commandLine, DetachedProcess | CreateBreakawayFromJob);
        if (error == ErrorAccessDenied)
        {
            Console.Error.WriteLine("mosh-server: Windows did not let the server leave the SSH session; it may end with it.");
            error = Create(commandLine, DetachedProcess);
        }

        if (error != 0)
        {
            throw new Win32Exception(error);
        }
    }

    private static int Create(string commandLine, uint flags)
    {
        var startup = new StartupInfo { Size = (uint)sizeof(StartupInfo) };
        ProcessInformation process;
        // CreateProcessW may write into the command line.
        var writable = (commandLine + '\0').ToCharArray();
        fixed (char* text = writable)
        {
            // Inherits no handle: sshd waits for every holder of its pipes.
            if (!CreateProcessW(null, text, null, null, false, flags, null, null, &startup, &process))
            {
                return Marshal.GetLastPInvokeError();
            }
        }

        CloseHandle(process.Thread);
        CloseHandle(process.Process);
        return 0;
    }

    // The rules CommandLineToArgvW reads by: backslashes count only before a quote.
    private static string CommandLine(IEnumerable<string> arguments)
    {
        var line = new StringBuilder();
        foreach (var argument in arguments)
        {
            if (line.Length > 0)
            {
                line.Append(' ');
            }

            line.Append('"');
            var backslashes = 0;
            foreach (var character in argument)
            {
                if (character == '"')
                {
                    line.Append('\\', backslashes + 1);
                }

                backslashes = character == '\\' ? backslashes + 1 : 0;
                line.Append(character);
            }

            line.Append('\\', backslashes).Append('"');
        }

        return line.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, WidthInCharacters, HeightInCharacters, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public nint Reserved2, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(char* application, char* commandLine, void* processAttributes, void* threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, void* environment, char* directory, StartupInfo* startup, ProcessInformation* process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
