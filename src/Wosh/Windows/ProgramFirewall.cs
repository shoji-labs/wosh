using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Wosh.Windows;

/// <summary>What Windows Firewall does with UDP sent to one program.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ProgramFirewall(string program)
{
    private const string RuleName = "mosh-server";
    private const string RulesKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    /// <summary>A block rule wins over any allow rule.</summary>
    public bool IsOpen()
    {
        var rules = Rules();
        return rules.Any(rule => rule.Allows) && !rules.Any(rule => rule.Blocks);
    }

    /// <summary>Allows the ports on private networks. Needs an administrator.</summary>
    /// <returns>The names of the block rules removed.</returns>
    public IReadOnlyList<string> Open(int firstPort, int lastPort)
    {
        // Windows makes these when its own question about the program is cancelled.
        string[] blocking = [.. Rules().Where(rule => rule.Blocks).Select(rule => rule.Name).Distinct()];
        foreach (var name in blocking)
        {
            Netsh("delete", "rule", $"name={name}", "dir=in", $"program={program}");
        }

        if (!Rules().Any(rule => rule.Allows))
        {
            Netsh("add", "rule", $"name={RuleName}", "dir=in", "action=allow", $"program={program}", "protocol=udp", $"localport={firstPort}-{lastPort}", "profile=private");
        }

        return blocking;
    }

    private FirewallRule[] Rules()
    {
        using var key = Registry.LocalMachine.OpenSubKey(RulesKey);
        return key is null ? [] : [.. key.GetValueNames().Select(name => key.GetValue(name)).OfType<string>().Select(FirewallRule.Parse).Where(rule => rule.Covers(program))];
    }

    private static void Netsh(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), ["advfirewall", "firewall", .. arguments])
        {
            RedirectStandardOutput = true,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"netsh: {output.Trim()}");
        }
    }
}
