namespace Wosh;

/// <summary>The program a session runs.</summary>
internal static class UserShell
{
    public static IReadOnlyList<string> Command(IReadOnlyList<string> requested)
    {
        if (requested.Count > 0 && requested[0].Length > 0)
        {
            return [NativePath(requested[0]), .. requested.Skip(1)];
        }

        var shell = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrEmpty(shell))
        {
            return [NativePath(shell)];
        }

        return [OperatingSystem.IsWindows() ? "pwsh.exe" : "/bin/sh"];
    }

    // Git's sh writes C:/path/pwsh.exe.
    private static string NativePath(string path) => path.Replace('/', Path.DirectorySeparatorChar);
}
