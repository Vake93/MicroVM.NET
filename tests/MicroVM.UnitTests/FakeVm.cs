namespace MicroVM.UnitTests;

/// <summary>A VM that halts when told to, and whose agent connection is up to the test.</summary>
internal sealed class FakeVm(
    Func<CancellationToken, Task<Stream>> connect,
    bool resumeWaitersInHalt = true,
    bool ended = true
) : IVmInstance
{
    // By default waiters resume inside Halt(), so the VM's state is up to date when it returns. A real VM resumes them
    // on the thread pool, in no fixed order.
    private readonly TaskCompletionSource _halted = new(
        resumeWaitersInHalt
            ? TaskCreationOptions.None
            : TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>
    /// A <see cref="LinuxVm"/> on this one, without an image, network, shares or host commands.
    /// </summary>
    public LinuxVm CreateLinuxVm(
        LinuxVmOptions? options = null,
        TempDisk.Attachment? tempDisk = null,
        TimeProvider? clock = null
    ) =>
        new(
            this,
            options ?? new LinuxVmOptions { Image = "alpine" },
            image: null,
            network: null,
            SharePlan.Planned.None,
            tempDisk
        )
        {
            Clock = clock ?? TimeProvider.System,
        };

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

    /// <summary>The agent never connects, unless the test sets this.</summary>
    public Func<CancellationToken, Task<Stream>> Accept { get; init; } =
        async ct =>
        {
            await Until.CancelledAsync(ct);
            throw new InvalidOperationException("Not reached.");
        };

    public Task<Stream> AcceptVsockAsync(uint port, CancellationToken ct) => Accept(ct);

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
