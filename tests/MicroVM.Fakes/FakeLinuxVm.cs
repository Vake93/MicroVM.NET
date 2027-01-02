namespace MicroVM.Fakes;

/// <summary>A VM whose commands write their own command line.</summary>
public sealed class FakeLinuxVm : ILinuxVm
{
    public VmState State => VmState.Running;
    public IReadOnlyList<PortForward> Ports => [new(HostPort: 8080, GuestPort: 80)];
    public IVmProcess? MainProcess => null;
    public ReadOnlyMemory<byte> File { get; init; }

    public Task<ExecResult> ExecAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        string user = options?.User is { } name ? $" as {name}" : "";
        return Task.FromResult(new ExecResult(0, string.Join(' ', command) + user, ""));
    }

    public Task<IVmProcess> StartProcessAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<IVmProcess>(new FakeProcess());

    public Task<int> RunInteractiveAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(4);

    public Task<VmConnection> ConnectAsync(
        int guestPort,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(new VmConnection(new MemoryStream()));

    public Task<byte[]> ReadFileAsync(
        string guestPath,
        CancellationToken cancellationToken = default
    ) => Task.FromResult(File.ToArray());

    public Task ReadFileAsync(
        string guestPath,
        Stream destination,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(destination);
        return destination.WriteAsync(File, cancellationToken).AsTask();
    }

    public Task WriteFileAsync(
        string guestPath,
        ReadOnlyMemory<byte> content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    ) => Task.CompletedTask;

    public Task WriteFileAsync(
        string guestPath,
        Stream content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    ) => Task.CompletedTask;

    public Task StopAsync(
        TimeSpan? gracePeriod = null,
        CancellationToken cancellationToken = default
    ) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class FakeProcess : IVmProcess
    {
        public Stream StandardInput => Stream.Null;
        public Stream StandardOutput => Stream.Null;
        public Stream StandardError => Stream.Null;

        public Task SignalAsync(int signal, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ResizeTerminalAsync(
            TerminalSize size,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(3);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
