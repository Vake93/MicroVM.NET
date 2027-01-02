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
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LinuxVm Run(
        FakeVm fake,
        TempDisk.Attachment? tempDisk = null,
        TimeSpan? startTimeout = null,
        TimeProvider? clock = null
    ) =>
        fake.CreateLinuxVm(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartTimeout = startTimeout ?? TimeSpan.FromSeconds(60),
            },
            tempDisk,
            clock
        );

    /// <summary>StartTimeout begins with the request to run the VM, not once that is answered.</summary>
    [Fact]
    public async Task AVmThatNeverRunsFailsAtItsStartTimeout()
    {
        FakeVm fake = new(_ => throw new IOException("No agent."))
        {
            Start = ct => Until.CancelledAsync(ct),
        };
        TestClock clock = new();
        await using LinuxVm vm = Run(fake, startTimeout: TimeSpan.FromSeconds(60), clock: clock);
        await using FakeVm halted = fake; // before the VM's own disposal, which waits for it by this clock
        Task boot = vm.BootAsync(null, new StartMeasurement("alpine"), new StartProgress(null), Ct);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(boot.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            boot.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        Assert.Contains("(StartTimeout)", e.Message, StringComparison.Ordinal);
    }

    /// <summary>Also with a StartTimeout that is longer than a timer can be.</summary>
    [Fact]
    public async Task CancellingAStartBeforeTheVmRunsIsACancellation()
    {
        FakeVm fake = new(_ => throw new IOException("No agent."))
        {
            Start = ct => Until.CancelledAsync(ct),
        };
        await using LinuxVm vm = Run(fake, startTimeout: TimeSpan.MaxValue);
        using CancellationTokenSource cts = new();
        Task boot = vm.BootAsync(
            null,
            new StartMeasurement("alpine"),
            new StartProgress(null),
            cts.Token
        );
        Assert.False(boot.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            boot.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        fake.Halt();
    }

    /// <summary>The agent can connect just before the start fails, or when nobody waits for it any more.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedStartClosesTheAgentsConnection(bool connectsBeforeTheFailure)
    {
        StuckStream connection = new(default, freeWrites: 0);
        TaskCompletionSource<Stream> accepted = new();
        FakeVm fake = new(_ => throw new IOException("No agent."))
        {
            Accept = _ => accepted.Task,
            Start = _ =>
                connectsBeforeTheFailure
                    ? throw new VmBackendException("It didn't resume.", "", null)
                    : Task.CompletedTask,
        };
        TestClock clock = new();
        await using LinuxVm vm = Run(fake, startTimeout: TimeSpan.FromSeconds(60), clock: clock);
        await using FakeVm halted = fake; // before the VM's own disposal, which waits for it by this clock
        if (connectsBeforeTheFailure)
            accepted.SetResult(connection);
        Task boot = vm.BootAsync(null, new StartMeasurement("alpine"), new StartProgress(null), Ct);
        if (!connectsBeforeTheFailure)
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            accepted.SetResult(connection);
        }
        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            boot.WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        Assert.Contains(
            connectsBeforeTheFailure ? "It didn't resume." : "(StartTimeout)",
            e.Message,
            StringComparison.Ordinal
        );
        Assert.Equal(1, connection.Disposals);
    }

    /// <summary>An openvmm that can't be stopped may still write to the disk.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDiskIsFreeOnlyWhenOpenVmmHasEnded(bool ended)
    {
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, cancellationToken: Ct);
        FakeVm fake = new(_ => throw new IOException("No agent."), ended: ended);
        LinuxVm vm = Run(fake, disk.Attach());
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
        FakeVm fake = NeverAnswers(out Task connecting);
        await using LinuxVm vm = Run(fake);
        using CancellationTokenSource cts = new();

        Task stop = vm.StopAsync(cancellationToken: cts.Token);
        await connecting.WaitAsync(Ct);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);
        Assert.Equal(VmState.Running, vm.State);

        fake.Halt();
        Assert.Equal(VmState.Crashed, vm.State);
    }

    [Fact]
    public async Task AHaltAfterAStopCancelledOnceItsRequestWasSentIsAStop()
    {
        await using FakeAgent agent = new();
        await using LinuxVm vm = Run(agent.Vm);
        using CancellationTokenSource cts = new();

        Task stop = vm.StopAsync(cancellationToken: cts.Token);
        Frame? request = await agent.AcceptAsync(Ct);
        Assert.Equal(FrameType.Shutdown, request?.Type);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop);

        agent.Vm.Halt();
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
        await using LinuxVm vm = Run(fake);

        Task stop = vm.StopAsync(cancellationToken: Ct);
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
        await using LinuxVm vm = Run(fake);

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
        await using LinuxVm vm = Run(fake);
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
    private static FakeVm NeverAnswers(out Task connecting)
    {
        TaskCompletionSource tried = new();
        connecting = tried.Task;
        return new FakeVm(async ct =>
        {
            tried.TrySetResult();
            await Until.CancelledAsync(ct);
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
            await using LinuxVm vm = Run(fake);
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
        await using LinuxVm vm = Run(agent.Vm);
        await using IVmProcess p = await agent.StartProcessAsync(vm, Ct);

        agent.Vm.Halt();
        await Assert.ThrowsAsync<VmFailedException>(() => p.WaitForExitAsync(Ct));
        await Assert.ThrowsAsync<VmFailedException>(() =>
            p.StandardInput.WriteAsync("x"u8.ToArray(), Ct).AsTask()
        );
        await Assert.ThrowsAsync<VmFailedException>(() => p.SignalAsync(15, Ct));
    }

    /// <summary>The write has its place in the window already, so only the connection can hold it up.</summary>
    [Fact]
    public async Task ACrashEndsAWriteThatTheGuestDoesNotTake()
    {
        StuckStream connection = new(Frames.Int(FrameType.Started, 1), freeWrites: 1);
        FakeVm fake = new(_ => Task.FromResult<Stream>(connection));
        await using LinuxVm vm = Run(fake);
        await using (IVmProcess p = await vm.StartProcessAsync(["cat"], Ct))
        {
            Task write = p.StandardInput.WriteAsync("x"u8.ToArray(), Ct).AsTask();
            await connection.Stuck.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            fake.Halt();
            await Assert.ThrowsAsync<VmFailedException>(() =>
                write.WaitAsync(TimeSpan.FromSeconds(10), Ct)
            );
        }
        Assert.Equal(1, connection.Disposals);
    }

    /// <summary>With an ordinary end, a reader would take half of the output for all of it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // only the call ended, as when the agent can't go on with it
    public async Task OutputThatIsCutShortEndsWithAnError(bool crash)
    {
        TestClock clock = new();
        await using FakeAgent agent = new();
        await using LinuxVm vm = Run(agent.Vm, clock: clock);
        await using FakeVm halted = agent.Vm; // before the VM's own disposal, which waits for it by this clock
        await using IVmProcess p = await agent.StartProcessAsync(vm, Ct);
        await agent.SendAsync(Frames.Data(FrameType.Stdout, "part"u8), Ct);
        byte[] buffer = new byte[16];
        Assert.Equal(4, await p.StandardOutput.ReadAsync(buffer, Ct));

        if (crash)
            agent.Vm.Halt();
        else
        {
            await agent.CloseCallAsync();
            await clock.PassAsync(LinuxVm.HaltReportDelay); // no crash is reported meanwhile
        }
        LinuxVmException read = await Assert.ThrowsAnyAsync<LinuxVmException>(() =>
            p.StandardOutput.ReadAsync(buffer, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
        Assert.Equal(crash, read is VmFailedException);
        await Assert.ThrowsAnyAsync<LinuxVmException>(() =>
            p.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
    }

    [Theory]
    [InlineData(false, 10_000u)] // the default
    [InlineData(true, 2_592_000_000u)] // 30 days: more doesn't fit the frame or a timer
    public async Task TheGuestIsToldTheGracePeriod(bool longest, uint milliseconds)
    {
        await using FakeAgent agent = new();
        await using LinuxVm vm = Run(agent.Vm);

        Task stop = vm.StopAsync(longest ? TimeSpan.MaxValue : null, Ct);
        Frame? request = await agent.AcceptAsync(Ct);
        Assert.Equal(FrameType.Shutdown, request?.Type);
        Assert.Equal(milliseconds, Frames.ReadUInt(request?.Payload));
        await agent.SendAsync(Frames.Empty(FrameType.ShutdownStarted), Ct);
        agent.Vm.Halt();
        await stop.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(VmState.Stopped, vm.State);
    }

    /// <summary>Such as Timeout.InfiniteTimeSpan, which would otherwise kill everything at once.</summary>
    [Fact]
    public async Task ANegativeGracePeriodIsRejected()
    {
        FakeVm fake = new(_ => throw new IOException("No agent."));
        await using LinuxVm vm = Run(fake);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            vm.StopAsync(Timeout.InfiniteTimeSpan, Ct)
        );
        Assert.Equal(VmState.Running, vm.State);
        fake.Halt();
    }

    [Fact]
    public async Task UsingAProcessThatExitedSaysSo()
    {
        await using FakeAgent agent = new();
        await using LinuxVm vm = Run(agent.Vm);
        await using IVmProcess p = await agent.StartProcessAsync(vm, Ct);

        await agent.SendAsync(new Exited(3, "").Encode(), Ct);
        Assert.Equal(3, await p.WaitForExitAsync(Ct));
        InvalidOperationException e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            p.StandardInput.WriteAsync("x"u8.ToArray(), Ct).AsTask()
        );
        Assert.Equal("The process has exited.", e.Message);
        agent.Vm.Halt();
    }

    [Fact]
    public async Task ACommandThatCannotStartThrowsTheAgentsReason()
    {
        await using FakeAgent agent = new();
        await using LinuxVm vm = Run(agent.Vm);
        Exited failed = new(126, "permission denied");
        ProcessStartException e = await Assert.ThrowsAsync<ProcessStartException>(() =>
            agent.StartProcessAsync(vm, Ct, failed.Encode())
        );
        Assert.Equal("Could not start cat: permission denied.", e.Message);
        Assert.Equal(126, e.ExitCode);
        agent.Vm.Halt();
    }

    /// <summary>A VM whose agent the test plays, for one call.</summary>
    private sealed class FakeAgent : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly TcpClient _client = new();
        private FrameStream? _frames;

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

        /// <summary>Takes the call's connection and reads what the host asks for.</summary>
        public async Task<Frame?> AcceptAsync(CancellationToken ct)
        {
            _frames = new FrameStream((await _listener.AcceptTcpClientAsync(ct)).GetStream());
            return await _frames.ReadAsync(ct);
        }

        /// <param name="vm">Runs <see cref="Vm"/>.</param>
        /// <param name="ct">Cancels the start.</param>
        /// <param name="answer">Started, unless given.</param>
        public async Task<IVmProcess> StartProcessAsync(
            LinuxVm vm,
            CancellationToken ct,
            ReadOnlyMemory<byte>? answer = null
        )
        {
            Task<IVmProcess> start = vm.StartProcessAsync(["cat"], ct);
            Frame? request = await AcceptAsync(ct);
            Assert.Equal(FrameType.Exec, request?.Type);
            await SendAsync(answer ?? Frames.Int(FrameType.Started, 1), ct);
            return await start;
        }

        public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) =>
            await Require.NotNull(_frames).WriteAsync(frame, ct);

        /// <summary>Ends the process's call without an exit code.</summary>
        public ValueTask CloseCallAsync() => Require.NotNull(_frames).DisposeAsync();

        public async ValueTask DisposeAsync()
        {
            if (_frames is not null)
                await _frames.DisposeAsync();
            _client.Dispose();
            _listener.Dispose();
        }
    }
}
