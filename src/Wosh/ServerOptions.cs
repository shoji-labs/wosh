using System.Net;

namespace Wosh;

/// <summary>
/// mosh-server's command line, as mosh clients write it:
/// <c>mosh-server new [-s] [-i address] [-p port[:port]] [-c colors] [-l NAME=VALUE] [-- command...]</c>.
/// </summary>
public sealed record ServerOptions
{
    public const string Usage = "Usage: mosh-server new [-s] [-i ADDRESS] [-p PORT[:PORT2]] [-c COLORS] [-l NAME=VALUE] [-- COMMAND...]\n       mosh-server setup";

    /// <summary>The hidden option naming the pipe on which the detached server tells its port and key.</summary>
    public const string AnnounceOption = "--announce";

    // mosh's own range.
    public int FirstPort { get; private init; } = 60000;

    public int LastPort { get; private init; } = 61000;

    public IPAddress Address { get; private init; } = IPAddress.Any;

    public IReadOnlyList<string> Command { get; private init; } = [];

    public string? AnnouncePipe { get; private init; }

    /// <summary>The options, or null when the command line is not understood.</summary>
    public static ServerOptions? Parse(IReadOnlyList<string> arguments, string? sshConnection)
    {
        var options = new ServerOptions();
        for (var i = 0; i < arguments.Count; i++)
        {
            var value = i + 1 < arguments.Count ? arguments[i + 1] : null;
            switch (arguments[i])
            {
                case "new" when i == 0:
                case "-v":
                    break;
                case "--":
                    return options with { Command = [.. arguments.Skip(i + 1)] };
                case "-s":
                    if (LoginAddress(sshConnection) is not { } login)
                    {
                        return null;
                    }

                    options = options with { Address = login };
                    break;
                case "-i" when IPAddress.TryParse(value, out var address):
                    options = options with { Address = address };
                    i++;
                    break;
                case "-p" when ParsePorts(value) is { } ports:
                    options = options with { FirstPort = ports.First, LastPort = ports.Last };
                    i++;
                    break;
                case "-c" or "-l" when value is not null:
                    i++; // colours and locale: ConPTY and UTF-8 settle both
                    break;
                case AnnounceOption when value is not null:
                    options = options with { AnnouncePipe = value };
                    i++;
                    break;
                default:
                    return null;
            }
        }

        return options;
    }

    // SSH_CONNECTION: client address, client port, server address, server port.
    private static IPAddress? LoginAddress(string? sshConnection) =>
        sshConnection?.Split(' ') is [_, _, var server, _] && IPAddress.TryParse(server, out var address) ? address : null;

    private static (int First, int Last)? ParsePorts(string? text)
    {
        var parts = text?.Split(':') ?? [];
        return parts.Length is 1 or 2
            && ushort.TryParse(parts[0], out var first)
            && ushort.TryParse(parts[^1], out var last)
            && first > 0
            && first <= last
            ? (first, last)
            : null;
    }
}
