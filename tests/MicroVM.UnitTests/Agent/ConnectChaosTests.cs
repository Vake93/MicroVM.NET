using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using MicroVM.Agent;

namespace MicroVM.UnitTests.Agent;

/// <summary>
/// Many random Connect calls at once: the library's own code against the agent's, in this process instead of a VM, so
/// they meet in far more ways per second. Every byte is checked, and in the end nothing may be left open.
/// </summary>
// Alone, as it uses every CPU and watches for failed tasks.
[CollectionDefinition(nameof(ConnectChaosTests), DisableParallelization = true)]
[Collection(nameof(ConnectChaosTests))]
[SupportedOSPlatform("linux")] // for the analyzer; the guard below skips it elsewhere
public class ConnectChaosTests
{
    /// <summary>What the server does once it has the header. The client sends data to all but Source.</summary>
    private enum Kind
    {
        Echo,
        Count,
        Source,
        AnswerEarly,
        AnswerEarlyAndEnd,
        Reset,
        Slow,
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManyCallsAtOnceEndAsTheirServersDo(bool loseConnections)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The agent's code runs only on Linux.");
        ChaosRun run = new();
        ChaosConnections connections = new(run.Seed, loseConnections);
        AgentState state = new();
        state.Configure(() => { });
        await using InProcessAgent agent = new(state, run);
        FakeVm fake = new(async ct => connections.Wrap(await agent.ConnectAsync(ct)));
        // Never stopped or disposed: that would ask the agent to end every process, here those of this machine.
        LinuxVm vm = fake.CreateLinuxVm();
        await using Servers servers = new(run);

        await run.RunAsync(32, async (random, id, name, ct) =>
        {
            try
            {
                await new Client(vm, servers, random, id).RunAsync(loseConnections, name, ct);
            }
            catch (Exception e)
                when (loseConnections && e is IOException or SocketException or LinuxVmException)
            { }
        });

        await vm.Connections.CloseAsync();
        TimeSpan flushed = TimeSpan.FromSeconds(15); // the agent gives a server 10 s to read the rest
        await run.ExpectAsync("The host's open connections", 0, flushed, () => connections.Open);
        await run.ExpectAsync("The agent's calls", 0, flushed, () => ActiveCalls(state));
        await run.ExpectAsync("The agent's open connections", 0, flushed, () => agent.Open);
        await run.ExpectAsync("The servers' open connections", 0, flushed, () => servers.Open);
        servers.CheckUploads();
        fake.Halt();
        run.AssertNoProblems();
        Assert.Equal(loseConnections, connections.Lost > 0);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_activeCalls")]
    private static extern ref int ActiveCalls(AgentState state);

    /// <summary>The agent's service on a Unix socket.</summary>
    private sealed class InProcessAgent : IAsyncDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("microvm-");
        private readonly UnixDomainSocketEndPoint _address;
        private readonly Acceptor _acceptor;

        public InProcessAgent(AgentState state, ChaosRun run)
        {
            GuestAgentService service = new(state);
            _address = new UnixDomainSocketEndPoint(Path.Combine(_directory.FullName, "agent"));
            Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(_address);
            _acceptor = new Acceptor(listener, run, service.HandleAsync);
        }

        public int Open => _acceptor.Open;

        public async Task<Stream> ConnectAsync(CancellationToken ct)
        {
            Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(_address, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }

        public async ValueTask DisposeAsync()
        {
            await _acceptor.DisposeAsync();
            _directory.Delete(recursive: true);
        }
    }

    /// <summary>Runs <paramref name="serve"/>, which closes the socket, for every connection.</summary>
    private sealed class Acceptor : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly Task _accepting;
        private int _open;

        public Acceptor(Socket listener, ChaosRun run, Func<Socket, Task> serve)
        {
            _listener = listener;
            _listener.Listen(1024);
            _accepting = Task.Run(async () =>
            {
                while (true)
                {
                    Socket socket = await _listener.AcceptAsync();
                    Interlocked.Increment(ref _open);
                    _ = Task.Run(() => ServeAsync(socket));
                }
            });

            async Task ServeAsync(Socket socket)
            {
                try
                {
                    await serve(socket);
                }
                catch (Exception e)
                {
                    run.AddProblem($"Serving a connection failed: {e}");
                }
                Interlocked.Decrement(ref _open);
            }
        }

        public int Open => Volatile.Read(ref _open);

        public async ValueTask DisposeAsync()
        {
            _listener.Dispose();
            await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>One TCP server of each kind. A client first sends its id and how many bytes it sends or wants.</summary>
    private sealed class Servers : IAsyncDisposable
    {
        private readonly Dictionary<Kind, (int Port, Acceptor Acceptor)> _servers = [];
        private readonly ConcurrentDictionary<long, int> _counted = new();
        private readonly ConcurrentDictionary<long, int> _uploads = new();
        private readonly ChaosRun _run;

        public Servers(ChaosRun run)
        {
            _run = run;
            foreach (Kind kind in Enum.GetValues<Kind>())
            {
                Socket listener = new(
                    AddressFamily.InterNetwork,
                    SocketType.Stream,
                    ProtocolType.Tcp
                );
                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                int port = Require.NotNull(listener.LocalEndPoint as IPEndPoint).Port;
                _servers[kind] = (port, new Acceptor(listener, run, s => ServeAsync(kind, s)));
            }
        }

        public int Open => _servers.Values.Sum(s => s.Acceptor.Open);

        public int Port(Kind kind) => _servers[kind].Port;

        public static byte[] Header(long id, int count)
        {
            byte[] header = new byte[12];
            BinaryPrimitives.WriteInt64LittleEndian(header, id);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), count);
            return header;
        }

        /// <summary>The client closed the connection right after its last write to a Count server.</summary>
        public void ExpectUpload(long id, int count) => _uploads[id] = count;

        public void CheckUploads()
        {
            foreach ((long id, int count) in _uploads)
                if (!_counted.TryGetValue(id, out int got) || got != count)
                    _run.AddProblem($"Call {id}: {got} of the {count} uploaded bytes arrived.");
        }

        public async ValueTask DisposeAsync()
        {
            foreach ((int _, Acceptor acceptor) in _servers.Values)
                await acceptor.DisposeAsync();
        }

        private async Task ServeAsync(Kind kind, Socket socket)
        {
            using Socket _ = socket; // closes it without the shutdown that a NetworkStream would do first
            try
            {
                socket.NoDelay = true;
                await using NetworkStream stream = new(socket, ownsSocket: false);
                byte[] header = new byte[12];
                await stream.ReadExactlyAsync(header);
                long id = BinaryPrimitives.ReadInt64LittleEndian(header);
                int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
                await ServeAsync(kind, socket, stream, id, count);
            }
            catch (IOException) { } // the client left
            catch (ChaosException e)
            {
                _run.AddProblem($"At the {kind} server: {e.Message}");
            }
        }

        private async Task ServeAsync(
            Kind kind,
            Socket socket,
            NetworkStream stream,
            long id,
            int count
        )
        {
            byte[] buffer = new byte[32 * 1024];
            switch (kind)
            {
                case Kind.Echo:
                    while (await stream.ReadAsync(buffer) is > 0 and int n)
                        await stream.WriteAsync(buffer.AsMemory(0, n));
                    break;
                case Kind.Count:
                    int got = await Pattern.ReadToEndAsync(stream, id, CancellationToken.None);
                    _counted[id] = got;
                    BinaryPrimitives.WriteInt32LittleEndian(buffer, got);
                    await stream.WriteAsync(buffer.AsMemory(0, 4));
                    break;
                case Kind.Source:
                    await stream.WriteAsync(Pattern.Bytes(id, count));
                    socket.Shutdown(SocketShutdown.Send);
                    while (await stream.ReadAsync(buffer) > 0) { }
                    break;
                case Kind.AnswerEarly: // the close with unread data is a reset
                    await stream.WriteAsync("too large"u8.ToArray());
                    break;
                case Kind.AnswerEarlyAndEnd:
                    await stream.WriteAsync("too large"u8.ToArray());
                    socket.Shutdown(SocketShutdown.Send);
                    break;
                case Kind.Reset:
                    socket.LingerState = new LingerOption(true, 0);
                    break;
                case Kind.Slow:
                    await Task.Delay(200);
                    while (await stream.ReadAsync(buffer) > 0) { }
                    break;
            }
        }
    }

    /// <summary>One call. The random numbers choose the server, how much data there is and when the client leaves.</summary>
    private sealed class Client(LinuxVm vm, Servers servers, Random random, long id)
    {
        private readonly Kind _kind = random.GetItems(Enum.GetValues<Kind>(), 1)[0];
        private readonly int _count = random.Next(
            random.GetItems([20, 5_000, 200_000, 1_500_000], 1)[0]
        );
        private readonly int _writeSize = 1 + random.Next(100_000);

        /// <summary>These servers close while the client still writes, and a write may then fail.</summary>
        private bool BreaksWrites =>
            _kind is Kind.AnswerEarly or Kind.AnswerEarlyAndEnd or Kind.Reset;

        public async Task RunAsync(bool mayBeLost, Action<string> name, CancellationToken ct)
        {
            int end = random.Next(4);
            name($"{_kind}, {(end == 0 ? "leaves" : end == 1 ? "cancels" : "whole")}");
            bool closesAtOnce = _kind == Kind.Count && random.Next(2) == 0;
            await using (VmConnection c = await vm.ConnectAsync(servers.Port(_kind), ct))
            {
                await c.WriteAsync(Servers.Header(id, _count), ct);
                if (end <= 1)
                    await LeaveEarlyAsync(c, cancel: end == 1, ct);
                else if (closesAtOnce)
                    await WriteAsync(c, ct);
                else
                    await FinishAsync(c, ct);
            }
            // If the connection may have been lost, nobody can tell whether it was.
            if (end > 1 && closesAtOnce && !mayBeLost)
                servers.ExpectUpload(id, _count);
        }

        private async Task FinishAsync(VmConnection c, CancellationToken ct)
        {
            switch (_kind)
            {
                case Kind.Echo:
                    Task write = WriteAndEndAsync(c, ct);
                    write.ObserveFault(); // the read may throw first
                    Expect(_count, await Pattern.ReadToEndAsync(c, id, ct));
                    await write;
                    break;
                case Kind.Count:
                    await WriteAndEndAsync(c, ct);
                    byte[] got = new byte[4];
                    await c.ReadExactlyAsync(got, ct);
                    Expect(_count, BinaryPrimitives.ReadInt32LittleEndian(got));
                    break;
                case Kind.Source:
                    Expect(_count, await Pattern.ReadToEndAsync(c, id, ct));
                    break;
                case Kind.AnswerEarly:
                case Kind.AnswerEarlyAndEnd:
                    Task upload = WriteAsync(c, ct);
                    upload.ObserveFault();
                    byte[] answer = new byte[9];
                    int n = await c.ReadAtLeastAsync(answer, answer.Length, false, ct);
                    Expect("too large", Encoding.ASCII.GetString(answer, 0, n));
                    // The server ended its side first, so the answer is known to be whole.
                    if (_kind == Kind.AnswerEarlyAndEnd)
                        Expect(0, await c.ReadAsync(answer, ct));
                    await IgnoreBrokenWriteAsync(upload);
                    break;
                case Kind.Reset:
                    WriteAsync(c, ct).ObserveFault(); // it may hear of the reset before the read does
                    await ExpectResetAsync(c, ct);
                    break;
                case Kind.Slow:
                    await WriteAndEndAsync(c, ct);
                    Expect(0, await c.ReadAsync(new byte[1], ct));
                    break;
            }
        }

        /// <summary>A normal end here would pass off a cut-off answer as a whole one.</summary>
        private async Task ExpectResetAsync(VmConnection c, CancellationToken ct)
        {
            try
            {
                int n = await c.ReadAsync(new byte[1], ct);
                throw new ChaosException($"Call {id}: a reset gave a read of {n} bytes.");
            }
            catch (IOException e)
                when (e.InnerException
                        is SocketException { SocketErrorCode: SocketError.ConnectionReset }
                ) { }
        }

        private async Task LeaveEarlyAsync(VmConnection c, bool cancel, CancellationToken ct)
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
                ct
            );
            if (cancel)
                stop.CancelAfter(TimeSpan.FromMilliseconds(random.Next(3)));
            Task write = _kind == Kind.Source ? Task.CompletedTask : WriteAsync(c, stop.Token);
            write.ObserveFault();
            Task read = c.ReadAsync(new byte[1 + random.Next(5000)], stop.Token).AsTask();
            read.ObserveFault();
            if (!cancel)
            {
                await Task.WhenAny(write, read);
                if (random.Next(2) == 0)
                    await Task.Delay(random.Next(20), ct); // meanwhile everything on the way fills up
                return;
            }
            try
            {
                await read;
                await write;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (IOException) when (BreaksWrites) { }
        }

        private async Task IgnoreBrokenWriteAsync(Task write)
        {
            try
            {
                await write;
            }
            catch (IOException) when (BreaksWrites) { }
        }

        private async Task WriteAndEndAsync(VmConnection c, CancellationToken ct)
        {
            await WriteAsync(c, ct);
            await c.CompleteWritesAsync(ct);
        }

        private async Task WriteAsync(VmConnection c, CancellationToken ct)
        {
            ReadOnlyMemory<byte> rest = Pattern.Bytes(id, _count);
            while (!rest.IsEmpty)
            {
                int n = Math.Min(_writeSize, rest.Length);
                await c.WriteAsync(rest[..n], ct);
                rest = rest[n..];
            }
        }

        private void Expect<T>(T expected, T actual)
        {
            if (!Equals(expected, actual))
                throw new ChaosException($"Call {id}: {actual} instead of {expected}.");
        }
    }
}
