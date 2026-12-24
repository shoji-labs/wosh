using System.IO.Pipes;
using Wosh;
using Wosh.Protocol;

if (args is ["setup"])
{
    return SetUp();
}

var options = ServerOptions.Parse(args, Environment.GetEnvironmentVariable("SSH_CONNECTION"));
if (options is null)
{
    Console.Error.WriteLine(ServerOptions.Usage);
    return 1;
}

return options.AnnouncePipe is { } pipe ? Serve(options, pipe) : StartDetached(args);

static int SetUp()
{
    if (OperatingSystem.IsWindows())
    {
        return Wosh.Windows.ServerSetup.Run();
    }

    Console.Error.WriteLine("mosh-server: setup is for Windows only.");
    return 1;
}

// What SSH runs: starts the server on its own, says where it is, and leaves.
static int StartDetached(string[] arguments)
{
    // The key goes over a pipe only this user can open, never a command line.
    var pipeName = $"wosh-{Guid.NewGuid():N}";
    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
    DetachedProcess.Start(Environment.ProcessPath!, [ServerOptions.AnnounceOption, pipeName, .. arguments.SkipWhile(argument => argument == "new")]);

    var startLimit = TimeSpan.FromSeconds(15);
    if (!pipe.WaitForConnectionAsync().Wait(startLimit) || new StreamReader(pipe).ReadLine() is not { Length: > 0 } connect)
    {
        Console.Error.WriteLine("mosh-server: the server did not start.");
        return 1;
    }

    Console.Write($"\r\nMOSH CONNECT {connect}\r\n");
    return 0;
}

static int Serve(ServerOptions options, string pipeName)
{
    DetachedProcess.LeaveTerminal();
    var key = PacketSeal.NewKey();
    using var link = ClientLink.Open(options.Address, options.FirstPort, options.LastPort, key);
    using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly))
    {
        pipe.Connect(TimeSpan.FromSeconds(5));
        using var writer = new StreamWriter(pipe);
        writer.WriteLine(link is null ? string.Empty : $"{link.Port} {PacketSeal.KeyText(key)}");
    }

    if (link is null)
    {
        return 1;
    }

    SessionLog.Write($"listening on {options.Address}:{link.Port}");
    try
    {
        using var session = new Session(link, UserShell.Command(options.Command));
        session.Run();
        return 0;
    }
    catch (Exception error)
    {
        SessionLog.Write(error.ToString()); // nobody sees this process: the log is all there is
        throw;
    }
}
