using System.Net.Sockets;
using MicroVM.Agent;

namespace MicroVM.UnitTests;

/// <summary>The host side of LinuxVm.ConnectAsync, with an agent the test plays.</summary>
public class ConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BytesGoBothWaysAndEachDirectionEndsByItself()
    {
        await using FakeServer server = new();
        await using VmConnection c = await server.ConnectAsync(8080);
        Assert.Equal(8080u, server.Port);

        await c.WriteAsync("ping"u8.ToArray(), Ct);
        await c.CompleteWritesAsync(Ct);
        await c.CompleteWritesAsync(Ct); // once more is harmless
        Frame data = await server.ReadAsync();
        Assert.Equal((FrameType.Stdin, "ping"), (data.Type, Encoding.UTF8.GetString(data.Payload)));
        Assert.Equal(FrameType.CloseStdin, (await server.ReadAsync()).Type);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.WriteAsync("more"u8.ToArray(), Ct).AsTask()
        );

        await server.SendAsync(Frames.Data(FrameType.Stdout, "pong"u8));
        await server.SendAsync(Frames.Empty(FrameType.CloseStdout));
        using StreamReader reader = new(c, leaveOpen: true);
        Assert.Equal("pong", await reader.ReadToEndAsync(Ct));
        Assert.Equal(FrameType.OutputTaken, (await server.ReadAsync()).Type);
        await server.CloseAsync(c);
    }

    /// <summary>The chunk still goes out after the cancellation, while the app may already reuse its buffer.</summary>
    [Fact]
    public async Task ACancelledWriteSendsWhatTheBufferHeld()
    {
        TaskCompletionSource release = new();
        TaskCompletionSource<byte[]> sent = new();
        SendWindow window = new(async frame =>
        {
            await release.Task;
            sent.SetResult(frame.ToArray());
        });
        byte[] buffer = "first"u8.ToArray();
        using CancellationTokenSource cts = new();
        Task write = window.SendAsync(buffer, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);

        "other"u8.CopyTo(buffer);
        release.SetResult();
        byte[] expected = Frames.Data(FrameType.Stdin, "first"u8).ToArray();
        Assert.Equal(expected, await sent.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    /// <summary>What an app's fake <see cref="ILinuxVm"/> would return.</summary>
    [Fact]
    public async Task AConnectionCanBeMadeFromAnyStream()
    {
        bool completed = false;
        MemoryStream stream = new();
        VmConnection c = new(stream, _ =>
        {
            completed = true;
            return Task.CompletedTask;
        });
        await c.WriteAsync("ping"u8.ToArray(), Ct);
        await c.CompleteWritesAsync(Ct);
        Assert.True(completed);
        Assert.Equal("ping"u8.ToArray(), stream.ToArray());
        stream.Position = 0;
        using (StreamReader reader = new(c))
            Assert.Equal("ping", await reader.ReadToEndAsync(Ct));
        Assert.False(stream.CanRead); // disposed with it
        await new VmConnection(new MemoryStream()).CompleteWritesAsync(Ct); // nothing to do
    }

    [Fact]
    public async Task TheStreamIsDisposedOnce()
    {
        CountingStream first = new();
        await using (new VmConnection(first)) { }
        Assert.Equal(1, first.Disposals);
        CountingStream second = new();
        using (new VmConnection(second)) { }
        Assert.Equal(1, second.Disposals);
    }

    private sealed class CountingStream : MemoryStream
    {
        public int Disposals { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposals++;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task ARefusedConnectionSaysSo()
    {
        await using FakeServer server = new();
        SocketException e = await Assert.ThrowsAsync<SocketException>(() =>
            server.ConnectAsync(
                81,
                new Disconnected((int)SocketError.ConnectionRefused, "Connection refused").Encode()
            )
        );
        Assert.Equal("Could not connect to port 81 in the guest: Connection refused", e.Message);
        Assert.Equal(SocketError.ConnectionRefused, e.SocketErrorCode);
    }

    [Fact]
    public async Task ABrokenConnectionFailsReadsAndWritesAfterTheDataBeforeIt()
    {
        await using FakeServer server = new();
        await using VmConnection c = await server.ConnectAsync(80);
        await server.SendAsync(Frames.Data(FrameType.Stdout, "last"u8));
        await server.SendAsync(
            new Disconnected((int)SocketError.ConnectionReset, "Connection reset by peer").Encode()
        );

        byte[] buffer = new byte[16];
        Assert.Equal(4, await c.ReadAsync(buffer, Ct));
        IOException read = await Assert.ThrowsAsync<IOException>(() =>
            c.ReadAsync(buffer, Ct).AsTask()
        );
        IOException write = await Assert.ThrowsAsync<IOException>(() =>
            c.WriteAsync(buffer, Ct).AsTask()
        );
        Assert.All([read, write], e =>
            Assert.Equal(
                SocketError.ConnectionReset,
                Assert.IsType<SocketException>(e.InnerException).SocketErrorCode
            )
        );
    }

    /// <summary>A server that doesn't read: the window fills, and the writer waits instead of filling memory.</summary>
    [Fact]
    public async Task AWriterWaitsForTheWindowAndFailsIfTheConnectionBreaksMeanwhile()
    {
        await using FakeServer server = new();
        await using VmConnection c = await server.ConnectAsync(80);
        byte[] full = new byte[AgentProtocol.StdinWindow * AgentProtocol.OutputChunk];
        Task write = c.WriteAsync(full, Ct).AsTask();
        for (int i = 0; i < AgentProtocol.StdinWindow; i++)
            Assert.Equal(AgentProtocol.OutputChunk, (await server.ReadAsync()).Payload.Length);
        await write;

        using CancellationTokenSource cts = new();
        Task cancelled = c.WriteAsync("cancelled"u8.ToArray(), cts.Token).AsTask();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        Task waiting = c.WriteAsync("waiting"u8.ToArray(), Ct).AsTask();
        await server.SendAsync(Frames.UInt(FrameType.StdinTaken, 1));
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // The cancelled one waited too: had it been sent, it would come first.
        Assert.Equal("waiting"u8.ToArray(), (await server.ReadAsync()).Payload);

        Task broken = c.WriteAsync(new byte[1], Ct).AsTask();
        await server.SendAsync(new Disconnected((int)SocketError.Shutdown, "Broken pipe").Encode());
        await Assert.ThrowsAsync<IOException>(() => broken.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task ACrashOfTheVmBreaksTheConnection()
    {
        await using FakeServer server = new();
        await using VmConnection c = await server.ConnectAsync(80);
        Task<int> read = c.ReadAsync(new byte[1], Ct).AsTask();
        server.Fake.Halt();
        IOException e = await Assert.ThrowsAsync<IOException>(() =>
            read.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        Assert.IsType<VmFailedException>(e.InnerException);
        await Assert.ThrowsAsync<IOException>(() => c.WriteAsync(new byte[1], Ct).AsTask());
    }

    [Fact]
    public async Task ACrashEndsAWriteThatTheGuestDoesNotTake()
    {
        StuckStream connection = new(Frames.Empty(FrameType.Connected), freeWrites: 1);
        FakeVm fake = new(_ => Task.FromResult<Stream>(connection));
        await using LinuxVm vm = fake.CreateLinuxVm();
        await using (VmConnection c = await vm.ConnectAsync(80, Ct))
        {
            Task write = c.WriteAsync("x"u8.ToArray(), Ct).AsTask();
            await connection.Stuck.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            fake.Halt();
            IOException e = await Assert.ThrowsAsync<IOException>(() =>
                write.WaitAsync(TimeSpan.FromSeconds(10), Ct)
            );
            Assert.IsType<VmFailedException>(e.InnerException);
        }
        Assert.Equal(1, connection.Disposals);
    }

    /// <summary>
    /// A waiting read ends with an error, not with 0 bytes, which would look like the end of the server's answer. Once the
    /// agent has confirmed that it has every write, the next call gets the connection.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposingEndsAWaitingReadAndWaitsForTheAgentToHaveTheWrites(bool async)
    {
        await using FakeServer server = new(clock: new TestClock()); // so it never gives up on the agent
        VmConnection c = await server.ConnectAsync(80);
        Task<int> read = c.ReadAsync(new byte[1], Ct).AsTask();
        await c.WriteAsync("last"u8.ToArray(), Ct);
        Task dispose = async ? c.DisposeAsync().AsTask() : Task.Run(c.Dispose, Ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            read.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        Assert.Equal(FrameType.Stdin, (await server.ReadAsync()).Type);
        Assert.Equal(FrameType.Close, (await server.ReadAsync()).Type);
        await server.SendAsync(Frames.Data(FrameType.Stdout, "unwanted"u8)); // sent before the agent saw the Close
        Assert.False(dispose.IsCompleted);

        await server.SendAsync(Frames.Empty(FrameType.Closed));
        await dispose.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            c.WriteAsync(new byte[1], Ct).AsTask()
        );

        // On the same connection, which it closes if it didn't wait for the agent.
        Task<VmConnection> next = server.Vm.ConnectAsync(81, Ct);
        Frame request = await server.ReadAsync();
        Assert.Equal((FrameType.Connect, 81u), (request.Type, Frames.ReadUInt(request.Payload)));
        await c.DisposeAsync(); // once more, and it leaves the next one alone
        await server.SendAsync(Frames.Empty(FrameType.Connected));
        await server.CloseAsync(await next);
    }

    [Fact]
    public async Task DisposingDoesNotWaitForeverForTheAgent()
    {
        TestClock clock = new();
        await using FakeServer server = new(clock: clock);
        VmConnection c = await server.ConnectAsync(80);
        Task dispose = c.DisposeAsync().AsTask();
        Assert.Equal(FrameType.Close, (await server.ReadAsync()).Type);
        Assert.False(dispose.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Null(await server.TryReadAsync());
    }

    /// <summary>Also when the reader hasn't noticed yet, so only the failed send knows why.</summary>
    [Fact]
    public async Task AVmThatDiesDuringTheCallIsAVmFailure()
    {
        await using FakeServer server = new(new BrokenStream());
        Task<VmConnection> connect = server.Vm.ConnectAsync(80, Ct);
        server.Fake.Halt();
        await Assert.ThrowsAsync<VmFailedException>(() =>
            connect.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
    }

    [Fact]
    public async Task TheGuestsTextInAFailureIsCleaned()
    {
        await using FakeServer server = new();
        await using VmConnection c = await server.ConnectAsync(80);
        await server.SendAsync(
            new Disconnected((int)SocketError.ConnectionReset, "reset \u001b[2J").Encode()
        );
        IOException e = await Assert.ThrowsAsync<IOException>(() =>
            c.ReadAsync(new byte[1], Ct).AsTask()
        );
        Assert.Contains("reset", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', e.Message);
    }

    [Fact]
    public async Task CancellingWhileTheAgentConnectsClosesTheCall()
    {
        await using FakeServer server = new();
        using CancellationTokenSource cts = new();
        Task<VmConnection> connect = server.Vm.ConnectAsync(80, cts.Token);
        await server.AcceptAsync();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.Null(await server.TryReadAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public async Task ABadPortIsRejected(int port)
    {
        await using FakeServer server = new();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            server.Vm.ConnectAsync(port, Ct)
        );
    }

    /// <summary>A VM with an agent for one Connect call.</summary>
    private sealed class FakeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly TcpClient _client = new();
        private FrameStream? _frames;

        public FakeServer(Stream? connection = null, TimeProvider? clock = null)
        {
            _listener.Start();
            Fake = new FakeVm(async ct =>
            {
                if (connection is not null)
                    return connection;
                await _client.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, ct);
                return _client.GetStream();
            });
            Vm = Fake.CreateLinuxVm(clock: clock);
        }

        public FakeVm Fake { get; }
        public LinuxVm Vm { get; }
        public uint Port { get; private set; }

        /// <summary>Answers with <paramref name="reply"/>, or Connected.</summary>
        public async Task<VmConnection> ConnectAsync(int port, ReadOnlyMemory<byte>? reply = null)
        {
            Task<VmConnection> connect = Vm.ConnectAsync(port, Ct);
            await AcceptAsync();
            await SendAsync(reply ?? Frames.Empty(FrameType.Connected));
            return await connect;
        }

        public async Task AcceptAsync()
        {
            _frames = new FrameStream((await _listener.AcceptTcpClientAsync(Ct)).GetStream());
            Frame request = await ReadAsync();
            Assert.Equal(FrameType.Connect, request.Type);
            Port = Frames.ReadUInt(request.Payload);
        }

        /// <summary>Disposes the connection, with an agent that confirms the close.</summary>
        public async Task CloseAsync(VmConnection c)
        {
            Task dispose = c.DisposeAsync().AsTask();
            Assert.Equal(FrameType.Close, (await ReadAsync()).Type);
            await SendAsync(Frames.Empty(FrameType.Closed));
            await dispose;
        }

        public async Task SendAsync(ReadOnlyMemory<byte> frame) =>
            await Require.NotNull(_frames).WriteAsync(frame, Ct);

        public async Task<Frame> ReadAsync()
        {
            Frame? frame = await TryReadAsync();
            Assert.True(frame.HasValue, "The connection ended.");
            return frame.Value;
        }

        public ValueTask<Frame?> TryReadAsync() => Require.NotNull(_frames).ReadAsync(Ct);

        public async ValueTask DisposeAsync()
        {
            Fake.Halt();
            await Vm.DisposeAsync();
            if (_frames is not null)
                await _frames.DisposeAsync();
            _client.Dispose();
            _listener.Dispose();
        }
    }

    /// <summary>Writes fail, and reads never return.</summary>
    private sealed class BrokenStream : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
            new(new TaskCompletionSource<int>().Task);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct) =>
            ValueTask.FromException(new IOException("Broken pipe."));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
