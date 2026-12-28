namespace MicroVM.Agent;

/// <summary>Called once, before Exec. The version comes first, so the agent can reject a mismatch before parsing more.</summary>
internal sealed record ConfigureRequest(
    uint ProtocolVersion,
    long UnixTimeNanos,
    string Hostname,
    Network? Network,
    IReadOnlyList<ShareMount> Mounts,
    bool Kvm,
    IReadOnlyList<string> HostCommands
)
{
    public ReadOnlyMemory<byte> Encode()
    {
        FrameWriter w = new(FrameType.Configure);
        w.U32(ProtocolVersion).I64(UnixTimeNanos).String(Hostname).Bool(Network is not null);
        if (Network is { } n)
        {
            w.String(n.AddressCidr).String(n.Gateway).Strings(n.DnsServers);
            w.U32((uint)n.ExtraHosts.Count);
            foreach (HostEntry h in n.ExtraHosts)
                w.String(h.Name).String(h.Address);
        }
        w.U32((uint)Mounts.Count);
        foreach (ShareMount m in Mounts)
            w.Byte((byte)m.Kind).String(m.Tag).String(m.GuestPath).Bool(m.ReadOnly);
        return w.Bool(Kvm).Strings(HostCommands).ToFrame();
    }

    public static uint ReadVersion(ReadOnlySpan<byte> payload) => new FrameReader(payload).U32();

    public static ConfigureRequest Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        uint version = r.U32();
        long time = r.I64();
        string hostname = r.String();
        Network? network = null;
        if (r.Bool())
        {
            string cidr = r.String();
            string gateway = r.String();
            List<string> dns = r.Strings();
            int hostCount = r.Count();
            List<HostEntry> hosts = new(hostCount);
            for (int i = 0; i < hostCount; i++)
                hosts.Add(new HostEntry(r.String(), r.String()));
            network = new Network(cidr, gateway, dns, hosts);
        }
        int mountCount = r.Count();
        List<ShareMount> mounts = new(mountCount);
        for (int i = 0; i < mountCount; i++)
            mounts.Add(new ShareMount((MountKind)r.Byte(), r.String(), r.String(), r.Bool()));
        bool kvm = r.Bool();
        List<string> hostCommands = r.Strings();
        r.End();
        return new ConfigureRequest(version, time, hostname, network, mounts, kvm, hostCommands);
    }
}

internal sealed record Network(
    string AddressCidr,
    string Gateway,
    IReadOnlyList<string> DnsServers,
    IReadOnlyList<HostEntry> ExtraHosts
);

/// <summary>A line added to the guest's /etc/hosts.</summary>
internal sealed record HostEntry(string Name, string Address);

internal enum MountKind : byte
{
    Virtiofs = 1,
}

internal sealed record ShareMount(MountKind Kind, string Tag, string GuestPath, bool ReadOnly);

internal sealed record ConfigureResponse(uint ProtocolVersion, string AgentVersion)
{
    public ReadOnlyMemory<byte> Encode() =>
        new FrameWriter(FrameType.Configured).U32(ProtocolVersion).String(AgentVersion).ToFrame();

    public static ConfigureResponse Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        ConfigureResponse response = new(r.U32(), r.String());
        r.End();
        return response;
    }
}

/// <summary>The first frame of an Exec call. The host fills it in before sending, so it is mutable.</summary>
internal sealed class ExecStart
{
    public List<string> Argv { get; init; } = [];
    public Dictionary<string, string> Env { get; init; } = new(StringComparer.Ordinal);
    public string Cwd { get; set; } = "";
    public string User { get; set; } = "";

    /// <summary>Set = run under a pseudo-terminal; its output comes as stdout.</summary>
    public TerminalSize? Terminal { get; set; }

    /// <summary>The bytes <see cref="Encode"/> needs besides the strings: two counts, and the terminal.</summary>
    public const int MaxFixedSize = 2 * sizeof(uint) + 1 + 2 * sizeof(uint);

    public ReadOnlyMemory<byte> Encode()
    {
        FrameWriter w = new(FrameType.Exec, 512);
        w.Strings(Argv).U32((uint)Env.Count);
        foreach ((string name, string value) in Env)
            w.String(name).String(value);
        w.String(Cwd).String(User).Bool(Terminal is not null);
        if (Terminal is { } t)
            w.U32(t.Columns).U32(t.Rows);
        return w.ToFrame();
    }

    public static ExecStart Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        ExecStart start = new() { Argv = r.Strings() };
        for (int i = r.Count(); i > 0; i--)
        {
            string name = r.String();
            if (!start.Env.TryAdd(name, r.String()))
                throw new InvalidDataException($"Environment variable '{name}' is set twice.");
        }
        start.Cwd = r.String();
        start.User = r.String();
        if (r.Bool())
            start.Terminal = new TerminalSize(r.U32(), r.U32());
        r.End();
        return start;
    }
}

internal sealed record TerminalSize(uint Columns, uint Rows)
{
    public ReadOnlyMemory<byte> Encode() =>
        new FrameWriter(FrameType.Resize).U32(Columns).U32(Rows).ToFrame();

    public static TerminalSize Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        TerminalSize size = new(r.U32(), r.U32());
        r.End();
        return size;
    }
}

/// <summary>
/// The first frame of a WriteFile call; the content follows as Stdin. "" and null keep the owner and the mode of a file
/// that exists.
/// </summary>
internal sealed record WriteFile(string Path, string Owner, uint? Mode)
{
    public ReadOnlyMemory<byte> Encode()
    {
        FrameWriter w = new(FrameType.WriteFile);
        w.String(Path).String(Owner).Bool(Mode is not null);
        if (Mode is { } mode)
            w.U32(mode);
        return w.ToFrame();
    }

    public static WriteFile Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        WriteFile file = new(r.String(), r.String(), r.Bool() ? r.U32() : null);
        r.End();
        return file;
    }
}

/// <summary>The last frame of a process. <paramref name="Error"/> says why it could not start, instead of Started; else "".</summary>
internal sealed record Exited(int ExitCode, string Error)
{
    public ReadOnlyMemory<byte> Encode() =>
        new FrameWriter(FrameType.Exited).I32(ExitCode).String(Error).ToFrame();

    public static Exited Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        Exited exited = new(r.I32(), r.String());
        r.End();
        return exited;
    }
}

/// <summary>
/// A Connect call's connection to the server failed or broke. <paramref name="SocketError"/> is a
/// <see cref="System.Net.Sockets.SocketError"/>, whose numbers are the same on every OS.
/// </summary>
internal sealed record Disconnected(int SocketError, string Message)
{
    public ReadOnlyMemory<byte> Encode() =>
        new FrameWriter(FrameType.Disconnected).I32(SocketError).String(Message).ToFrame();

    public static Disconnected Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        Disconnected disconnected = new(r.I32(), r.String());
        r.End();
        return disconnected;
    }
}

/// <summary>
/// The first frame of a HostCommand call, from the program in the guest: what was typed. It then takes Stdout and Stderr
/// until Exited, and closes the connection. It reads its own standard input only when asked: each StdinTaken allows that
/// many more Stdin frames, and there are none before the first.
/// </summary>
internal sealed record HostCommandStart(
    string Name,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory
)
{
    public ReadOnlyMemory<byte> Encode() =>
        new FrameWriter(FrameType.HostCommand)
            .String(Name)
            .Strings(Arguments)
            .String(WorkingDirectory)
            .ToFrame();

    public static HostCommandStart Decode(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        HostCommandStart start = new(r.String(), r.Strings(), r.String());
        r.End();
        return start;
    }
}
