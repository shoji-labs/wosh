using System.Runtime.Versioning;

namespace Wosh.Windows;

/// <summary>
/// Undoes what Git's sh, which phone clients start the server through, does
/// to the environment: it puts its Unix tools before Windows' own.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LoginEnvironment
{
    // Set by Git's sh for programs of its own.
    private static readonly string[] ShellVariables = ["MSYSTEM", "SHLVL", "PWD", "OLDPWD", "_"];

    /// <summary>The changes that give a program the environment of a new login; null removes a variable.</summary>
    public static IEnumerable<KeyValuePair<string, string?>> Changes()
    {
        string?[] paths =
        [
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
        ];
        yield return new("PATH", string.Join(Path.PathSeparator, paths.Where(path => !string.IsNullOrEmpty(path)).Select(path => path!.TrimEnd(Path.PathSeparator))));
        foreach (var variable in ShellVariables)
        {
            yield return new(variable, null);
        }
    }
}
