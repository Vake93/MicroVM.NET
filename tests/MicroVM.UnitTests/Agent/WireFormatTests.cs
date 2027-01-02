using MicroVM.Agent;
using WireTerminalSize = MicroVM.Agent.TerminalSize;

namespace MicroVM.UnitTests.Agent;

/// <summary>
/// The exact bytes of some frames. Round trips pass also when both sides change together, but an agent that was built
/// before, with the same protocol version, then misreads the host. So when one of these fails, the change needs a new
/// <see cref="AgentProtocol.Version"/>, and then new bytes here.
/// </summary>
public class WireFormatTests
{
    private const string Configure =
        "52000000 01" // length of the type and payload, type
        + "0C000000 0100000000000000" // version, time
        + "02000000 766D" // host name "vm"
        + "01 03000000 612F31 01000000 67" // a network: address "a/1", gateway "g"
        + "01000000 01000000 64" // DNS servers "d"
        + "01000000 01000000 68 01000000 69" // hosts "h" = "i"
        + "01000000 01 01000000 73 02000000 2F70 01" // mounts: virtiofs "s" at "/p", read-only
        + "00" // no KVM
        + "01000000 01000000 63"; // host commands "c"

    private const string Exec =
        "32000000 02"
        + "02000000 02000000 6C73 02000000 2D6C" // "ls", "-l"
        + "01000000 01000000 41 01000000 31" // A=1
        + "01000000 2F 01000000 75" // in "/", as "u"
        + "01 50000000 18000000"; // a terminal of 80 by 24

    [Fact]
    public void TheseAreTheBytesOfThisVersion() => Assert.Equal(12u, AgentProtocol.Version);

    [Fact]
    public void ConfigureIsAsBefore()
    {
        ConfigureRequest request = new(
            12,
            1,
            "vm",
            new Network("a/1", "g", ["d"], [new HostEntry("h", "i")]),
            [new ShareMount(MountKind.Virtiofs, "s", "/p", ReadOnly: true)],
            Kvm: false,
            HostCommands: ["c"]
        );
        AssertBytes(Configure, request.Encode());

        ConfigureRequest decoded = ConfigureRequest.Decode(Payload(Configure));
        Assert.Equal(12u, decoded.ProtocolVersion);
        Assert.Equal(1, decoded.UnixTimeNanos);
        Assert.Equal("vm", decoded.Hostname);
        Network network = Require.NotNull(decoded.Network);
        Assert.Equal(("a/1", "g"), (network.AddressCidr, network.Gateway));
        Assert.Equal(["d"], network.DnsServers);
        Assert.Equal([new HostEntry("h", "i")], network.ExtraHosts);
        Assert.Equal(request.Mounts, decoded.Mounts);
        Assert.False(decoded.Kvm);
        Assert.Equal(["c"], decoded.HostCommands);
    }

    [Fact]
    public void ExecIsAsBefore()
    {
        ExecStart start = new()
        {
            Argv = ["ls", "-l"],
            Env = { ["A"] = "1" },
            Cwd = "/",
            User = "u",
            Terminal = new WireTerminalSize(80, 24),
        };
        AssertBytes(Exec, start.Encode());

        ExecStart decoded = ExecStart.Decode(Payload(Exec));
        Assert.Equal(["ls", "-l"], decoded.Argv);
        Assert.Equal(start.Env, decoded.Env);
        Assert.Equal(("/", "u"), (decoded.Cwd, decoded.User));
        Assert.Equal(new WireTerminalSize(80, 24), decoded.Terminal);
    }

    [Fact]
    public void OtherMessagesAreAsBefore()
    {
        const string Configured = "0A000000 40 0C000000 01000000 31";
        AssertBytes(Configured, new ConfigureResponse(12, "1").Encode());
        Assert.Equal(new ConfigureResponse(12, "1"), ConfigureResponse.Decode(Payload(Configured)));

        const string WriteAFile = "11000000 06 02000000 2F66 01000000 6F 01 A4010000";
        AssertBytes(WriteAFile, new WriteFile("/f", "o", 0x1A4).Encode());
        Assert.Equal(new WriteFile("/f", "o", 0x1A4), WriteFile.Decode(Payload(WriteAFile)));

        const string HostCommand = "14000000 07 01000000 6E 01000000 01000000 61 01000000 2F";
        AssertBytes(HostCommand, new HostCommandStart("n", ["a"], "/").Encode());
        HostCommandStart command = HostCommandStart.Decode(Payload(HostCommand));
        Assert.Equal(("n", "/"), (command.Name, command.WorkingDirectory));
        Assert.Equal(["a"], command.Arguments);

        const string HasExited = "0A000000 45 89000000 01000000 78";
        AssertBytes(HasExited, new Exited(137, "x").Encode());
        Assert.Equal(new Exited(137, "x"), Exited.Decode(Payload(HasExited)));

        const string Broke = "0A000000 49 68000000 01000000 72";
        AssertBytes(Broke, new Disconnected(104, "r").Encode());
        Assert.Equal(new Disconnected(104, "r"), Disconnected.Decode(Payload(Broke)));
    }

    /// <summary>A connection to port 80 whose two sides then close.</summary>
    [Fact]
    public void AConnectionIsAsBefore()
    {
        AssertBytes("05000000 04 50000000", Frames.UInt(FrameType.Connect, 80));
        AssertBytes("01000000 47", Frames.Empty(FrameType.Connected));
        AssertBytes("03000000 0A 6869", Frames.Data(FrameType.Stdin, "hi"u8));
        AssertBytes("05000000 46 01000000", Frames.UInt(FrameType.StdinTaken, 1));
        AssertBytes("03000000 43 6869", Frames.Data(FrameType.Stdout, "hi"u8));
        AssertBytes("01000000 0B", Frames.Empty(FrameType.CloseStdin));
        AssertBytes("01000000 48", Frames.Empty(FrameType.CloseStdout));
        AssertBytes("01000000 0E", Frames.Empty(FrameType.OutputTaken));
        AssertBytes("01000000 0F", Frames.Empty(FrameType.Close));
        AssertBytes("01000000 4A", Frames.Empty(FrameType.Closed));
    }

    private static byte[] Bytes(string hex) =>
        Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    private static ReadOnlySpan<byte> Payload(string hex) => Bytes(hex).AsSpan(Frames.HeaderSize);

    private static void AssertBytes(string hex, ReadOnlyMemory<byte> frame) =>
        Assert.Equal(Convert.ToHexString(Bytes(hex)), Convert.ToHexString(frame.Span));
}
