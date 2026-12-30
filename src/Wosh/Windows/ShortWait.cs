using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Wosh.Windows;

/// <summary>
/// Calls <paramref name="onDue"/>, on its own thread, a few milliseconds from
/// now. Windows ends every other wait at its clock's next tick, up to 16 ms
/// late, and does not let a program without a window ask for a faster clock.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class ShortWait
{
    /// <summary>Waits longer than this need no help: the clock's tick is short beside them.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMilliseconds(60);

    private const uint HighResolution = 0x00000002; // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
    private const uint AllAccess = 0x001F0003; // TIMER_ALL_ACCESS
    private const uint Forever = uint.MaxValue;

    private readonly nint _timer;
    private readonly Action _onDue;

    public ShortWait(Action onDue)
    {
        _onDue = onDue;
        _timer = CreateWaitableTimerExW(0, 0, HighResolution, AllAccess);
        if (_timer == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        // Neither is ever closed: there is one, for as long as the program runs.
        new Thread(CallWhenDue) { IsBackground = true }.Start();
    }

    /// <summary>Replaces the wait before, if it is not over.</summary>
    public void Start(TimeSpan wait)
    {
        var due = -Math.Max(1, wait.Ticks); // negative: from now, in the 100 ns that a TimeSpan's ticks are too
        SetWaitableTimer(_timer, in due, 0, 0, 0, false);
    }

    private void CallWhenDue()
    {
        while (WaitForSingleObject(_timer, Forever) == 0)
        {
            _onDue();
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(nint timer, in long due, int period, nint routine, nint argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);
}
