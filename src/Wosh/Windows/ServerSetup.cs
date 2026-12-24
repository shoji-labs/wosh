using System.Net.NetworkInformation;
using System.Runtime.Versioning;

namespace Wosh.Windows;

/// <summary>
/// <c>mosh-server setup</c>: opens the firewall for this program and checks
/// what else a mosh client needs to reach it.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ServerSetup
{
    private const int SshPort = 22;

    /// <returns>The exit code: 0 when a mosh client can connect.</returns>
    public static int Run()
    {
        // Each check reports, whatever the others found.
        bool[] ready = [OpenFirewall(), FindSshServer(), FindOnLoginPath()];
        FindSh();
        return ready.All(isReady => isReady) ? 0 : 1;
    }

    private static bool OpenFirewall()
    {
        var program = RealPath(Environment.ProcessPath!);
        var firewall = new ProgramFirewall(program);
        var defaults = new ServerOptions();
        var ports = $"UDP {defaults.FirstPort}-{defaults.LastPort}";
        if (firewall.IsOpen())
        {
            return Report(true, $"Firewall: already open for {program}");
        }

        if (!Environment.IsPrivilegedProcess)
        {
            return Report(false, "Firewall: closed. Run 'mosh-server setup' again as administrator to open it.");
        }

        foreach (var name in firewall.Open(defaults.FirstPort, defaults.LastPort))
        {
            Report(true, $"Firewall: removed the rule '{name}', which blocked this program");
        }

        return firewall.IsOpen()
            ? Report(true, $"Firewall: opened {ports} on private networks for {program}")
            : Report(false, "Firewall: still closed. Another rule or a policy blocks this program.");
    }

    private static bool FindSshServer() =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(listener => listener.Port == SshPort)
            ? Report(true, $"SSH server: listening on port {SshPort}")
            : Report(false, $"SSH server: nothing listens on port {SshPort}. Install OpenSSH Server under Settings > System > Optional features, then start the service 'sshd'.");

    private static bool FindOnLoginPath()
    {
        if (LoginEnvironment.Find("mosh-server.exe") is not { } found)
        {
            return Report(false, $"PATH: SSH logins do not find mosh-server. Add {Path.GetDirectoryName(Environment.ProcessPath)} to your PATH.");
        }

        return string.Equals(RealPath(found), RealPath(Environment.ProcessPath!), StringComparison.OrdinalIgnoreCase)
            ? Report(true, $"PATH: SSH logins find {found}")
            : Report(false, $"PATH: SSH logins find another copy, {found}. Run setup from that one, or remove it.");
    }

    // Not required: most clients start the server directly.
    private static void FindSh() =>
        _ = LoginEnvironment.Find("sh.exe") is { } found
            ? Report(true, $"sh: SSH logins find {found}")
            : Report(false, @"sh: not found. Only some clients, such as RootShell, need it: install Git for Windows and add its 'bin' folder to your PATH.");

    // The firewall knows a program by its real path; winget starts it through a link.
    private static string RealPath(string program) =>
        File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program;

    private static bool Report(bool isReady, string text)
    {
        Console.WriteLine($"{(isReady ? "[ok]  " : "[todo]")} {text}");
        return isReady;
    }
}
