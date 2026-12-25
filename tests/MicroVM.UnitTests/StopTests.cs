using System.Net.Sockets;
using MicroVM.Agent;

namespace MicroVM.UnitTests;

/// <summary>
/// What a halt means: it counts as asked for only once the guest was told to shut down, and it ends calls that are
/// still connecting.
/// </summary>
[Collection(nameof(MetricsTests))] // its calls count in the metrics, which are the whole process's
public class StopTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static RunningVm Run(
        FakeVm fake,
        TempDisk.Attachment? tempDisk = null,
        TimeSpan? startTimeout = null
    ) =>
        new(
            fake,
            new LinuxVmOptions
            {
                Image = "alpine",
                StartTimeout = startTimeout ?? TimeSpan.FromSeconds(60),
            },
            image: null,
            network: null,
            SharePlan.Planned.None,
            tempDisk
        );

    /// <summary>StartTimeout begins with the request to run the VM, not once that is answered.</summary>
    [Fact]
    public async Task AVmThatNeverRunsFailsAtItsStartTimeout()
    {
        FakeVm fake = new(_ => throw new IOException("No agent."))
        {
            Start = ct => Task.Delay(Timeout.Infinite, ct),
        };
        await using RunningVm vm = Run(fake, startTimeout: TimeSpan.FromMilliseconds(50));
        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.BootAsync(null, new StartMeasurement("alpine"), Ct)
                .WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        Assert.Contains("(StartTimeout)", e.Message, StringComparison.Ordinal);
        fake.Halt();
    }

    [Fact]
    public async Task CancellingAStartBeforeTheVmRunsIsACancellation()
    {
        FakeVm fake = new(_ => throw new IOException("No agent."))
        {
            Start = ct => Task.Delay(Timeout.Infinite, ct),
        };
        await using RunningVm vm = Run(fake);
        using CancellationTokenSource cts = new(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            vm.BootAsync(null, new StartMeasurement("alpine"), cts.Token)
                .WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        fake.Halt();
    }

    /// <summary>An openvmm that can't be stopped may still write to the disk.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDiskIsFreeOnlyWhenOpenVmmHasEnded(bool ended)
    {
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, ct: Ct);
        FakeVm fake = new(_ => throw new IOException("No agent."), ended: ended);
        RunningVm vm = Run(fake, disk.Attach());
        fake.Halt();
        await vm.DisposeAsync();
        if (ended)
            await disk.Attach().DisposeAsync();
        else
            Assert.Throws<InvalidOperationException>(() => disk.Attach());
    }

    [Fact]
    public async Task AHaltAfterAStopCancelledBeforeItsRequestIsACrash()
    {
        TaskCompletionSource connecting = new();
        FakeVm fake = new(async ct =>
        {
            connecting.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Not reached.");
        });
        await using RunningVm vm = Run(fake);
        using CancellationTokenSource cts = new();

        Task stop = vm.StopAsync(ct: cts.Token);
        await connecting.Task.WaitAsync(Ct);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);
        Assert.Equal(VmState.Running, vm.State);

        fake.Halt();
        Assert.Equal(VmState.Crashed, vm.State);
    }

    [Fact]
    public async Task AHaltAfterAStopCancelledOnceItsRequestWasSentIsAStop()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new();
        FakeVm fake = new(async ct =>
        {
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            return client.GetStream();
        });
        await using RunningVm vm = Run(fake);
        using CancellationTokenSource cts = new();

        Task stop = vm.StopAsync(ct: cts.Token);
        using TcpClient agent = await listener.AcceptTcpClientAsync(Ct);
        Frame? request = await new FrameStream(agent.GetStream()).ReadAsync(Ct);
        Assert.Equal(FrameType.Shutdown, request?.Type);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);

        fake.Halt();
        Assert.Equal(VmState.Stopped, vm.State);
    }

    [Fact]
    public async Task ACrashThatBreaksTheStopRequestIsStillACrash()
    {
        TaskCompletionSource connecting = new();
        FakeVm fake = new(_ =>
        {
            connecting.SetResult();
            throw new IOException("The connection broke.");
        });
        await using RunningVm vm = Run(fake);

        Task stop = vm.StopAsync(ct: Ct);
        await connecting.Task.WaitAsync(Ct);
        fake.Halt();
        await stop;
        Assert.Equal(VmState.Crashed, vm.State);
    }

    /// <summary>A guest that dies before it answers the connection leaves the socket open, with nothing to read.</summary>
    [Fact]
    public async Task ACrashWhileACallConnectsFailsTheCall()
    {
        FakeVm fake = NeverAnswers(out Task connecting);
        await using RunningVm vm = Run(fake);

        Task exec = vm.ExecAsync(["true"], CancellationToken.None);
        await connecting.WaitAsync(Ct);
        fake.Halt();
        await Assert.ThrowsAsync<VmFailedException>(() =>
            exec.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
    }

    [Fact]
    public async Task CancellingACallWhileItConnectsIsACancellation()
    {
        FakeVm fake = NeverAnswers(out Task connecting);
        await using RunningVm vm = Run(fake);
        using CancellationTokenSource cts = new();

        Task exec = vm.ExecAsync(["true"], cts.Token);
        await connecting.WaitAsync(Ct);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            exec.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        fake.Halt();
    }

    /// <summary>A VM whose agent never answers a connection; <paramref name="connecting"/> ends when one is tried.</summary>
    static FakeVm NeverAnswers(out Task connecting)
    {
        TaskCompletionSource tried = new();
        connecting = tried.Task;
        return new FakeVm(async ct =>
        {
            tried.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Not reached.");
        });
    }

    /// <summary>
    /// A call whose connection breaks waits for the halt, and may hear of it before the VM's state has changed. So many
    /// calls: which comes first is up to the thread pool.
    /// </summary>
    [Fact]
    public async Task CallsBrokenByACrashReportTheCrash()
    {
        for (int round = 0; round < 50; round++)
        {
            FakeVm fake = new(
                _ => throw new IOException("The connection broke."),
                resumeWaitersInHalt: false
            );
            await using RunningVm vm = Run(fake);
            Task<ExecResult>[] calls =
            [
                .. Enumerable.Range(0, 24).Select(_ => vm.ExecAsync(["true"], Ct)),
            ];
            fake.Halt();
            foreach (Task<ExecResult> call in calls)
                await Assert.ThrowsAsync<VmFailedException>(() => call);
        }
    }

    [Fact]
    public async Task UsingAProcessThatWentDownWithTheVmReportsTheCrash()
    {
        await using FakeAgent agent = new();
        await using RunningVm vm = Run(agent.Vm);
        await using VmProcess p = await agent.StartProcessAsync(vm, Ct);

        agent.Vm.Halt();
        await Assert.ThrowsAsync<VmFailedException>(() => p.WaitForExitAsync(Ct));
        await Assert.ThrowsAsync<VmFailedException>(() =>
            p.StandardInput.WriteAsync("x"u8.ToArray(), Ct).AsTask()
        );
        await Assert.ThrowsAsync<VmFailedException>(() => p.SignalAsync(15, Ct));
    }

    [Fact]
    public async Task UsingAProcessThatExitedSaysSo()
    {
        await using FakeAgent agent = new();
        await using RunningVm vm = Run(agent.Vm);
        await using VmProcess p = await agent.StartProcessAsync(vm, Ct);

        await agent.SendAsync(new Exited(3, "").Encode(), Ct);
        Assert.Equal(3, await p.WaitForExitAsync(Ct));
        InvalidOperationException e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            p.StandardInput.WriteAsync("x"u8.ToArray(), Ct).AsTask()
        );
        Assert.Equal("The process has exited.", e.Message);
        agent.Vm.Halt();
    }

    /// <summary>A VM whose agent the test plays, for one process.</summary>
    sealed class FakeAgent : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly TcpClient _client = new();
        FrameStream? _frames;

        public FakeAgent()
        {
            _listener.Start();
            Vm = new FakeVm(async ct =>
            {
                await _client.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, ct);
                return _client.GetStream();
            });
        }

        public FakeVm Vm { get; }

        public async Task<VmProcess> StartProcessAsync(RunningVm vm, CancellationToken ct)
        {
            Task<VmProcess> start = vm.StartProcessAsync(new() { Command = ["cat"] }, ct);
            _frames = new FrameStream((await _listener.AcceptTcpClientAsync(ct)).GetStream());
            Frame? request = await _frames.ReadAsync(ct);
            Assert.Equal(FrameType.Exec, request?.Type);
            await SendAsync(Frames.Int(FrameType.Started, 1), ct);
            return await start;
        }

        public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) =>
            await Require.NotNull(_frames).WriteAsync(frame, ct);

        public async ValueTask DisposeAsync()
        {
            if (_frames is not null)
                await _frames.DisposeAsync();
            _client.Dispose();
            _listener.Dispose();
        }
    }

    /// <summary>A VM that halts when told to, and whose agent connection is up to the test.</summary>
    sealed class FakeVm(
        Func<CancellationToken, Task<Stream>> connect,
        bool resumeWaitersInHalt = true,
        bool ended = true
    ) : IVmInstance
    {
        // By default waiters resume inside Halt(), so the VM's state is up to date when it returns. A real VM resumes them
        // on the thread pool, in no fixed order.
        readonly TaskCompletionSource _halted = new(
            resumeWaitersInHalt
                ? TaskCreationOptions.None
                : TaskCreationOptions.RunContinuationsAsynchronously
        );

        public void Halt() => _halted.TrySetResult();

        public Task Halted => _halted.Task;

        public bool Ended => ended;

        public Task<Stream> ConnectVsockAsync(uint port, CancellationToken ct) => connect(ct);

        public string ReadConsoleTail() => "";

        public string ReadVmmLog() => "";

        public ValueTask DisposeAsync()
        {
            Halt();
            return ValueTask.CompletedTask;
        }

        public Func<CancellationToken, Task> Start { get; init; } =
            _ => throw new NotSupportedException();

        public Task StartAsync(CancellationToken ct) => Start(ct);

        /// <summary>The agent never connects.</summary>
        public async Task<Stream> AcceptVsockAsync(uint port, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Not reached.");
        }

        public Task<IPAddress> MapHostAddressAsync(IPAddress hostAddress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task WriteConsoleAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
            throw new NotSupportedException();

        public event Action<ReadOnlyMemory<byte>>? ConsoleOutput
        {
            add { }
            remove { }
        }
    }
}
