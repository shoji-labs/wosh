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
        yield return new("PATH", string.Join(Path.PathSeparator, Folders()));
        foreach (var variable in ShellVariables)
        {
            yield return new(variable, null);
        }
    }

    /// <summary>The program a new login runs by this file name, or null.</summary>
    public static string? Find(string fileName) =>
        Folders().Select(folder => Path.Combine(folder, fileName)).FirstOrDefault(File.Exists);

    private static IEnumerable<string> Folders() =>
        new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User }
            .Select(target => Environment.GetEnvironmentVariable("PATH", target) ?? string.Empty)
            .SelectMany(path => path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
}
