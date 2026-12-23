namespace MicroVM.Agent;

/// <summary>Called once, before Exec. The version comes first, so the agent can reject a mismatch before parsing more.</summary>
internal sealed record ConfigureRequest(
    uint ProtocolVersion,
    long UnixTimeNanos,
    string Hostname,
    Network? Network,
    IReadOnlyList<Mount> Mounts,
    bool Kvm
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
        foreach (Mount m in Mounts)
            w.Byte((byte)m.Kind).String(m.Tag).String(m.GuestPath).Bool(m.ReadOnly);
        return w.Bool(Kvm).ToFrame();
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
            List<HostEntry> hosts = new(r.Count());
            for (int i = hosts.Capacity; i > 0; i--)
                hosts.Add(new HostEntry(r.String(), r.String()));
            network = new Network(cidr, gateway, dns, hosts);
        }
        List<Mount> mounts = new(r.Count());
        for (int i = mounts.Capacity; i > 0; i--)
            mounts.Add(new Mount((MountKind)r.Byte(), r.String(), r.String(), r.Bool()));
        bool kvm = r.Bool();
        r.End();
        return new ConfigureRequest(version, time, hostname, network, mounts, kvm);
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

internal sealed record Mount(MountKind Kind, string Tag, string GuestPath, bool ReadOnly);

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

/// <summary>Frames with no fields, one integer, raw bytes or a message.</summary>
internal static class Frames
{
    public static ReadOnlyMemory<byte> Empty(FrameType type) => new FrameWriter(type, 0).ToFrame();

    public static ReadOnlyMemory<byte> Int(FrameType type, int value) =>
        new FrameWriter(type, 4).I32(value).ToFrame();

    public static ReadOnlyMemory<byte> UInt(FrameType type, uint value) =>
        new FrameWriter(type, 4).U32(value).ToFrame();

    /// <summary>Stdin, stdout or stderr: the payload is the bytes themselves, with no length.</summary>
    public static ReadOnlyMemory<byte> Data(FrameType type, ReadOnlySpan<byte> data)
    {
        if (data.Length > AgentProtocol.MaxChunk)
            throw new ArgumentOutOfRangeException(nameof(data), "A chunk is at most 64 KiB.");
        byte[] frame = new byte[DataOffset + data.Length];
        data.CopyTo(frame.AsSpan(DataOffset));
        return DataInPlace(type, frame, data.Length);
    }

    /// <summary>Where the bytes of a data frame start.</summary>
    public const int DataOffset = 5;

    /// <summary>The same without a copy: the bytes are already in the buffer, at <see cref="DataOffset"/>.</summary>
    public static ReadOnlyMemory<byte> DataInPlace(FrameType type, byte[] buffer, int count)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)(1 + count));
        buffer[4] = (byte)type;
        return buffer.AsMemory(0, DataOffset + count);
    }

    public static ReadOnlyMemory<byte> Error(string message) =>
        new FrameWriter(FrameType.Error).String(message).ToFrame();

    public static void ReadEmpty(ReadOnlySpan<byte> payload) => new FrameReader(payload).End();

    public static int ReadInt(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        int value = r.I32();
        r.End();
        return value;
    }

    public static uint ReadUInt(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        uint value = r.U32();
        r.End();
        return value;
    }

    public static string ReadError(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        string message = r.String();
        r.End();
        return message;
    }
}
