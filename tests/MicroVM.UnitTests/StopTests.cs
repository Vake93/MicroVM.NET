using System.Net.Sockets;
using MicroVM.Agent;

namespace MicroVM.UnitTests;

/// <summary>Whether a halt counts as asked for: only once the guest was told to shut down.</summary>
public class StopTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static RunningVm Run(FakeVm fake) =>
        new(
            fake,
            new LinuxVmOptions { Image = "alpine" },
            image: null,
            network: null,
            SharePlan.Planned.None
        );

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

    /// <summary>A VM that halts when told to, and whose agent connection is up to the test.</summary>
    sealed class FakeVm(Func<CancellationToken, Task<Stream>> connect) : IVmInstance
    {
        // Continuations run inside Halt(), so the VM's state is up to date when it returns.
        readonly TaskCompletionSource _halted = new();

        public void Halt() => _halted.TrySetResult();

        public Task Halted => _halted.Task;

        public Task<Stream> ConnectVsockAsync(uint port, CancellationToken ct) => connect(ct);

        public string ReadConsoleTail() => "";

        public string ReadVmmLog() => "";

        public ValueTask DisposeAsync()
        {
            Halt();
            return ValueTask.CompletedTask;
        }

        public Task StartAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<Stream> AcceptVsockAsync(uint port, CancellationToken ct) =>
            throw new NotSupportedException();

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
