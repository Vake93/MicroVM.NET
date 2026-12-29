using System.Buffers.Binary;
using System.Security.Cryptography;
using MicroVM.Agent;
using WireTerminalSize = MicroVM.Agent.TerminalSize;

namespace MicroVM.UnitTests.Agent;

public class FramesTests
{
    private static async Task<Frame> ReadBack(ReadOnlyMemory<byte> frame)
    {
        await using FrameStream frames = new(new MemoryStream(frame.ToArray()));
        return Next(await frames.ReadAsync(TestContext.Current.CancellationToken));
    }

    private static Frame Next(Frame? frame)
    {
        Assert.True(frame.HasValue, "The stream ended.");
        return frame.Value;
    }

    [Fact]
    public void AFrameIsLengthThenTypeThenPayload()
    {
        byte[] frame = Frames.Int(FrameType.Signal, -2).ToArray();
        Assert.Equal(9, frame.Length);
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(frame)); // type + 4 bytes
        Assert.Equal((byte)FrameType.Signal, frame[4]);
        Assert.Equal(-2, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(5)));
    }

    [Fact]
    public async Task ConfigureRoundTrips()
    {
        ConfigureRequest sent = new(
            AgentProtocol.Version,
            1_700_000_000_123_456_789,
            "vm-ab12",
            new Network(
                "192.168.127.2/24",
                "192.168.127.1",
                ["192.168.127.1"],
                [new HostEntry("host.vm.internal", "192.168.127.254")]
            ),
            [
                new ShareMount(MountKind.Virtiofs, "s0", "/data", true),
                new ShareMount(MountKind.Virtiofs, "s1", "/ü", false),
            ],
            Kvm: true,
            HostCommands: ["get-secret", "notify"]
        );
        Frame frame = await ReadBack(sent.Encode());
        Assert.Equal(FrameType.Configure, frame.Type);
        Assert.Equal(AgentProtocol.Version, ConfigureRequest.ReadVersion(frame.Payload));

        ConfigureRequest got = ConfigureRequest.Decode(frame.Payload);
        Assert.Equal(sent.ProtocolVersion, got.ProtocolVersion);
        Assert.Equal(sent.UnixTimeNanos, got.UnixTimeNanos);
        Assert.Equal(sent.Hostname, got.Hostname);
        Assert.True(got.Kvm);
        Assert.Equal(["get-secret", "notify"], got.HostCommands);
        Assert.Equal(sent.Mounts, got.Mounts);
        Network network = Require.NotNull(got.Network);
        Assert.Equal("192.168.127.2/24", network.AddressCidr);
        Assert.Equal("192.168.127.1", network.Gateway);
        Assert.Equal(["192.168.127.1"], network.DnsServers);
        Assert.Equal([new HostEntry("host.vm.internal", "192.168.127.254")], network.ExtraHosts);
    }

    [Fact]
    public void ConfigureWithoutNetworkOrMountsRoundTrips()
    {
        ConfigureRequest sent = new(AgentProtocol.Version, 0, "", null, [], false, []);
        ConfigureRequest got = ConfigureRequest.Decode(sent.Encode()[5..].Span);
        Assert.Null(got.Network);
        Assert.Empty(got.Mounts);
        Assert.False(got.Kvm);
        Assert.Empty(got.HostCommands);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("app:staff", 0x180u)]
    public async Task WriteFileRoundTrips(string owner, uint? mode)
    {
        WriteFile sent = new("/srv/ü", owner, mode);
        Frame frame = await ReadBack(sent.Encode());
        Assert.Equal(FrameType.WriteFile, frame.Type);
        Assert.Equal(sent, WriteFile.Decode(frame.Payload));
    }

    [Fact]
    public async Task HostCommandStartRoundTrips()
    {
        HostCommandStart sent = new("get-secret", ["", "ü", "--help"], "/srv/ü");
        Frame frame = await ReadBack(sent.Encode());
        Assert.Equal(FrameType.HostCommand, frame.Type);
        HostCommandStart got = HostCommandStart.Decode(frame.Payload);
        Assert.Equal(sent.Name, got.Name);
        Assert.Equal(sent.Arguments, got.Arguments);
        Assert.Equal(sent.WorkingDirectory, got.WorkingDirectory);
    }

    [Fact]
    public async Task ExecStartRoundTrips()
    {
        ExecStart sent = new()
        {
            Argv = ["sh", "-c", "echo hi"],
            Cwd = "/work",
            User = "1000:1000",
            Terminal = new WireTerminalSize(120, 40),
        };
        sent.Env["PATH"] = "/bin";
        sent.Env["EMPTY"] = "";
        Frame frame = await ReadBack(sent.Encode());
        Assert.Equal(FrameType.Exec, frame.Type);

        ExecStart got = ExecStart.Decode(frame.Payload);
        Assert.Equal(sent.Argv, got.Argv);
        Assert.Equal(sent.Env, got.Env);
        Assert.Equal("/work", got.Cwd);
        Assert.Equal("1000:1000", got.User);
        Assert.Equal(new WireTerminalSize(120, 40), got.Terminal);

        Assert.Null(
            ExecStart
                .Decode(
                    new ExecStart { Argv = ["true"] }
                        .Encode()[5..]
                        .Span
                )
                .Terminal
        );
    }

    [Fact]
    public async Task RepliesRoundTrip()
    {
        Frame configured = await ReadBack(new ConfigureResponse(5, "1.2.3").Encode());
        Assert.Equal(FrameType.Configured, configured.Type);
        Assert.Equal(
            new ConfigureResponse(5, "1.2.3"),
            ConfigureResponse.Decode(configured.Payload)
        );

        Frame exited = await ReadBack(new Exited(137, "killed").Encode());
        Assert.Equal(new Exited(137, "killed"), Exited.Decode(exited.Payload));

        Frame broken = await ReadBack(new Disconnected(10061, "refused").Encode());
        Assert.Equal(FrameType.Disconnected, broken.Type);
        Assert.Equal(new Disconnected(10061, "refused"), Disconnected.Decode(broken.Payload));

        Frame error = await ReadBack(Frames.Error("no /dev/kvm"));
        Assert.Equal(FrameType.Error, error.Type);
        Assert.Equal("no /dev/kvm", Frames.ReadError(error.Payload));

        Frame empty = await ReadBack(Frames.Empty(FrameType.CloseStdin));
        Assert.Empty(empty.Payload);
    }

    [Fact]
    public async Task DataFramesCarryTheBytesAsThePayload()
    {
        byte[] data = [.. Enumerable.Range(0, AgentProtocol.MaxChunk).Select(i => (byte)i)];
        Frame frame = await ReadBack(Frames.Data(FrameType.Stdout, data));
        Assert.Equal(FrameType.Stdout, frame.Type);
        Assert.Equal(data, frame.Payload);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Frames.Data(FrameType.Stdin, new byte[AgentProtocol.MaxChunk + 1])
        );
    }

    [Fact]
    public void TruncatedOrOverlongPayloadsAreRejected()
    {
        byte[] payload = new Exited(1, "boom").Encode()[5..].ToArray();
        Assert.Throws<InvalidDataException>(() =>
            Exited.Decode(payload.AsSpan(0, payload.Length - 1))
        );
        Assert.Throws<InvalidDataException>(() => Exited.Decode([.. payload, 0]));
        Assert.Throws<InvalidDataException>(() => Frames.ReadEmpty([0]));
    }

    [Fact]
    public void LengthsBeyondTheFrameAreRejectedWithoutAllocating()
    {
        // A string claiming 4 GiB, and a list claiming a billion elements, in a frame of a few bytes.
        Assert.Throws<InvalidDataException>(() => Frames.ReadError([0xFF, 0xFF, 0xFF, 0xFF, 1]));
        byte[] hugeList = [0x00, 0xCA, 0x9A, 0x3B];
        Assert.Throws<InvalidDataException>(() => ExecStart.Decode(hugeList));
    }

    [Fact]
    public void BadBooleansAndInvalidUtf8AreRejected()
    {
        byte[] payload = new WriteFile("", "", null).Encode()[5..].ToArray();
        payload[^1] = 2;
        Assert.Throws<InvalidDataException>(() => WriteFile.Decode(payload));
        Assert.Throws<InvalidDataException>(() => Frames.ReadError([1, 0, 0, 0, 0xFF]));
    }

    [Fact]
    public void ADuplicateEnvironmentVariableIsRejected()
    {
        FrameWriter w = new(FrameType.Exec);
        w.Strings(["true"]).U32(2).String("A").String("1").String("A").String("2");
        w.String("").String("").Bool(false);
        Assert.Throws<InvalidDataException>(() => ExecStart.Decode(w.ToFrame()[5..].Span));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(AgentProtocol.MaxPayload + 2u)]
    [InlineData(0x04000000u)] // an HTTP/2 SETTINGS frame read as a length: another release's agent
    public async Task ABadFrameLengthIsRejected(uint length)
    {
        byte[] header = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(header, length);
        await using FrameStream frames = new(new MemoryStream(header));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            frames.ReadAsync(TestContext.Current.CancellationToken).AsTask()
        );
    }

    [Fact]
    public async Task TheStreamEndingBetweenFramesIsNullAndInsideOneIsAnError()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] two =
        [
            .. Frames.Empty(FrameType.CloseStdin).ToArray(),
            .. Frames.Int(FrameType.Signal, 2).ToArray(),
        ];
        await using (FrameStream frames = new(new MemoryStream(two)))
        {
            Assert.Equal(FrameType.CloseStdin, Next(await frames.ReadAsync(ct)).Type);
            Assert.Equal(2, Frames.ReadInt(Next(await frames.ReadAsync(ct)).Payload));
            Assert.Null(await frames.ReadAsync(ct));
        }
        await using (FrameStream frames = new(new MemoryStream(two[..7])))
        {
            await frames.ReadAsync(ct);
            await Assert.ThrowsAsync<EndOfStreamException>(() => frames.ReadAsync(ct).AsTask());
        }
    }

    /// <summary>Frames that share the read buffer, fill it, end at its edge or are larger, however the bytes arrive.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(5000)]
    [InlineData(int.MaxValue)]
    public async Task FramesArriveWholeWhateverEachReadBrings(int mostPerRead)
    {
        int[] sizes = [0, 1, 1000, 16_379, 16_380, 3, 65_536, 0, 40_000, 10_000, 6_360, 5];
        List<byte[]> payloads = [];
        List<byte> bytes = [];
        foreach (int size in sizes)
        {
            byte[] payload = RandomNumberGenerator.GetBytes(size);
            payloads.Add(payload);
            bytes.AddRange(Frames.Data(FrameType.Stdout, payload).Span);
        }
        await using FrameStream frames = new(new SlowStream([.. bytes], mostPerRead));
        foreach (byte[] payload in payloads)
            Assert.Equal(
                payload,
                Next(await frames.ReadAsync(TestContext.Current.CancellationToken)).Payload
            );
        Assert.Null(await frames.ReadAsync(TestContext.Current.CancellationToken));
    }

    private sealed class SlowStream(byte[] bytes, int mostPerRead) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => base.ReadAsync(buffer[..Math.Min(buffer.Length, mostPerRead)], cancellationToken);
    }

    [Fact]
    public async Task AWriteThatFailsAfterItsCallerGaveUpIsNotReported()
    {
        string message = $"late {Guid.NewGuid()}";
        bool reported = await UnobservedFaults.ReportedAsync(message, async () =>
        {
            TaskCompletionSource fail = new();
            await using FrameStream frames = new(new FailingStream(fail.Task, message));
            using CancellationTokenSource cts = new();
            Task write = frames.WriteAsync(Frames.Empty(FrameType.CloseStdin), cts.Token);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
            fail.SetResult();
        });
        Assert.False(reported);
    }

    /// <summary>Writes wait for <paramref name="when"/>, then fail.</summary>
    private sealed class FailingStream(Task when, string message) : MemoryStream
    {
        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await when;
            throw new IOException(message);
        }
    }

    /// <summary>What was read already belongs to the next call, and the old one can't write into it.</summary>
    [Fact]
    public async Task TheNextCallGetsTheStreamAndWhatWasRead()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ReadOnlyMemory<byte> both = Frames.Join(
            Frames.Empty(FrameType.Closed),
            Frames.UInt(FrameType.Connect, 80)
        );
        MemoryStream stream = new();
        stream.Write(both.Span);
        stream.Position = 0;
        FrameStream first = new(stream);
        Assert.Equal(FrameType.Closed, Next(await first.ReadAsync(ct)).Type);

        await using FrameStream second = Require.NotNull(first.Next());
        Assert.Null(first.Next());
        await first.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            first.WriteAsync(Frames.Empty(FrameType.CloseStdin), ct)
        );
        Assert.Equal(80u, Frames.ReadUInt(Next(await second.ReadAsync(ct)).Payload));
        await second.WriteAsync(Frames.Empty(FrameType.Connected), ct);
        Assert.Equal(both.Length + Frames.HeaderSize, stream.Length);
    }

    [Fact]
    public async Task TheNextCallCanWaitForALateWrite()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TaskCompletionSource fail = new();
        await using FrameStream first = new(new FailingStream(fail.Task, "late"));
        Task write = first.WriteAsync(Frames.Empty(FrameType.CloseStdin), ct);
        Assert.Null(first.Next());

        Task<FrameStream?> next = Task.Run(() => first.Next(TimeSpan.FromSeconds(30)), ct);
        fail.SetResult();
        await Assert.ThrowsAsync<IOException>(() => write);
        await using FrameStream second = Require.NotNull(await next);
    }

    [Fact]
    public async Task NothingFollowsTheLastFrameOfACall()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        MemoryStream stream = new();
        await using FrameStream frames = new(stream);
        await frames.WriteAsync(new Exited(0, "").Encode(), ct, last: true);
        long length = stream.Length;
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            frames.WriteAsync(Frames.UInt(FrameType.StdinTaken, 1), ct)
        );
        Assert.Equal(length, stream.Length);
    }

    [Fact]
    public async Task APayloadIsOverwrittenOnlyAfterItWasGivenBack()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] Full(byte value) => [.. Enumerable.Repeat(value, AgentProtocol.OutputChunk)];
        byte[] bytes =
        [
            .. Frames.Data(FrameType.Stdout, Full(1)).Span,
            .. Frames.Data(FrameType.Stdout, Full(2)).Span,
            .. Frames.Data(FrameType.Stdout, Full(3)).Span,
        ];
        await using FrameStream frames = new(new MemoryStream(bytes));
        byte[] first = Next(await frames.ReadAsync(ct)).Payload;
        byte[] second = Next(await frames.ReadAsync(ct)).Payload;
        Assert.Equal(Full(1), first);
        frames.Reuse(first);
        byte[] third = Next(await frames.ReadAsync(ct)).Payload;
        Assert.Same(first, third);
        Assert.Equal(Full(3), third);
        Assert.Equal(Full(2), second);
    }
}
