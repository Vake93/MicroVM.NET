namespace MicroVM.Agent;

/// <summary>
/// The agent's part in host commands (SPEC section 8). In the image each one is this same binary under another name, see
/// <see cref="HostCommandProgram"/>. The agent only gives such a program one of the connections that the host keeps open,
/// and has no part in the call itself.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class HostCommands
{
    public const string Socket = AgentProtocol.HostCommandFolder + "/socket";

    /// <summary>In the agent's own root, then mounted read-only in the image.</summary>
    private const string Source = "/host";

    public static void SetUp(IReadOnlyList<string> names, string root)
    {
        if (names.Count == 0)
            return;
        string programs =
            Source + AgentProtocol.HostCommandPath[AgentProtocol.HostCommandFolder.Length..];
        Directory.CreateDirectory(programs);
        foreach (string name in names)
        {
            if (name.Length == 0 || name[0] == '.' || name.Contains('/', StringComparison.Ordinal))
                throw new AgentException($"Invalid host command name '{name}'.");
            // Not a symlink: the program finds its name in /proc/self/exe, which follows those.
            if (Native.link("/init", $"{programs}/{name}") != 0)
                throw Failure($"create host command {name}");
        }

        string socket = Source + Socket[AgentProtocol.HostCommandFolder.Length..];
        int programsWaiting = UnixSocket.Listen(socket);
        if (programsWaiting < 0)
            throw Failure($"listen on {socket}");
        const UnixFileMode Everyone =
            UnixFileMode.UserRead
            | UnixFileMode.UserWrite
            | UnixFileMode.GroupRead
            | UnixFileMode.GroupWrite
            | UnixFileMode.OtherRead
            | UnixFileMode.OtherWrite;
        File.SetUnixFileMode(socket, Everyone);
        int connections = VsockNative.Listen(AgentProtocol.HostCommandVsockPort);
        // A thread of its own, from before the guest runs anything: see WorkerThreads.
        new Thread(() => HandOver(programsWaiting, connections)) { IsBackground = true }.Start();
        MountInImage(root);
    }

    /// <summary>
    /// One connection for each program, in the order they came. The kernel holds the programs that wait, and the
    /// connections that nobody needs yet.
    /// </summary>
    private static void HandOver(int programs, int connections)
    {
        int connection = -1;
        try
        {
            while (true)
            {
                int program = Native.Accept(programs, "the host command socket");
                if (connection < 0)
                    connection = VsockNative.AcceptFd(connections);
                // The program may have been killed while it waited; the next one gets the connection then.
                if (UnixSocket.SendFile(program, connection))
                {
                    Native.close(connection);
                    connection = -1;
                }
                Native.close(program);
            }
        }
        catch (InvalidOperationException e)
        {
            // Unhandled, it would end PID 1. Without the sockets, programs fail at once instead of waiting forever.
            Native.close(programs);
            Native.close(connections);
            if (connection >= 0)
                Native.close(connection);
            Native.WriteConsole($"microvm-agent: host commands stopped working: {e.Message}\n");
        }
    }

    private static void MountInImage(string root)
    {
        const string Path = AgentProtocol.HostCommandFolder;
        int target = ImageFolder.OpenOrCreate(root, Path, "Could not add the host commands");
        try
        {
            string mountPoint = new FileInfo($"/proc/self/fd/{target}").LinkTarget
                ?? throw new AgentException($"Could not read where {Path} is.");
            // A bind mount takes flags only when it is remounted.
            const uint Flags =
                Native.MS_REMOUNT
                | Native.MS_BIND
                | Native.MS_RDONLY
                | Native.MS_NOSUID
                | Native.MS_NODEV;
            if (
                Native.mount(Source, mountPoint, null, Native.MS_BIND, null) != 0
                || Native.mount(null, mountPoint, null, Flags, null) != 0
            )
                throw Failure($"mount {Path}");
        }
        finally
        {
            Native.close(target);
        }
    }

    private static AgentException Failure(string what) =>
        new($"Could not {what}: {Native.ErrnoText(Native.Errno)}");
}
