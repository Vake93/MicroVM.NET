using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// One guest process: one Exec connection to the agent. Disposing it before the process exits closes the connection,
/// and the agent kills the process group.
/// </summary>
internal sealed class AgentProcess : IVmProcess
{
    private static readonly TimeSpan CloseStdinTimeout = TimeSpan.FromSeconds(5);

    private readonly LinuxVm _vm;
    private readonly FrameStream _frames;
    private readonly SendWindow _stdinWindow;
    private readonly CancellationTokenSource _callCts;
    private readonly OutputStream _stdout;
    private readonly OutputStream _stderr;
    private readonly InputStream _stdin;
    private readonly TaskCompletionSource<int> _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource<int> _exited = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly string _name;
    private readonly bool _hasTerminal;
    private readonly ExecMeasurement? _measurement;
    private Task _reader = Task.CompletedTask;
    private bool _stdinClosed;
    private int _disposed;

    private AgentProcess(
        LinuxVm vm,
        FrameStream frames,
        string name,
        bool dropUnreadOutput,
        bool hasTerminal,
        ExecMeasurement? measurement
    )
    {
        _vm = vm;
        _frames = frames;
        _name = name;
        _hasTerminal = hasTerminal;
        _measurement = measurement;
        _callCts = CancellationTokenSource.CreateLinkedTokenSource(vm.Gone);
        _stdout = new OutputStream(dropUnreadOutput, frames.Reuse);
        _stderr = new OutputStream(dropUnreadOutput, frames.Reuse);
        _stdin = new InputStream(this);
        _stdinWindow = new SendWindow(frame => SendAsync(frame, CancellationToken.None));
    }

    /// <summary><paramref name="measurement"/> is null for the main process, which isn't measured.</summary>
    public static Task<AgentProcess> StartAsync(
        LinuxVm vm,
        ExecStart start,
        bool dropUnreadOutput,
        ExecMeasurement? measurement,
        CancellationToken ct
    ) =>
        StartAsync(
            vm,
            start.Encode(),
            start.Argv[0],
            dropUnreadOutput,
            start.Terminal is not null,
            measurement,
            ct
        );

    /// <summary>A ReadFile or WriteFile call, which the agent answers as it does an Exec.</summary>
    public static Task<AgentProcess> StartFileCallAsync(
        LinuxVm vm,
        ReadOnlyMemory<byte> call,
        CancellationToken ct
    ) =>
        StartAsync(
            vm,
            call,
            "the helper process",
            dropUnreadOutput: false,
            hasTerminal: false,
            measurement: null,
            ct
        );

    private static async Task<AgentProcess> StartAsync(
        LinuxVm vm,
        ReadOnlyMemory<byte> call,
        string name,
        bool dropUnreadOutput,
        bool hasTerminal,
        ExecMeasurement? measurement,
        CancellationToken ct
    )
    {
        FrameStream frames = await vm.ConnectAgentAsync(ct).ConfigureAwait(false);
        AgentProcess p = new(vm, frames, name, dropUnreadOutput, hasTerminal, measurement);
        try
        {
            p._reader = p.ReadAsync();
            await p.SendAsync(call, ct).ConfigureAwait(false);
            await p._started.Task.WaitAsync(ct).ConfigureAwait(false);
            return p;
        }
        catch
        {
            await p.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Stream StandardInput => _stdin;
    public Stream StandardOutput => _stdout;
    public Stream StandardError => _stderr;

    internal OutputStream Stdout => _stdout;
    internal OutputStream Stderr => _stderr;

    public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _exited.Task.WaitAsync(cancellationToken);

    public bool HasExited => _exited.Task.IsCompleted;

    public Task SignalAsync(int signal, CancellationToken cancellationToken = default)
    {
        if (signal is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(signal), signal, "Signals are 1 to 64.");
        return SendAsync(Frames.Int(FrameType.Signal, signal), cancellationToken);
    }

    public Task ResizeTerminalAsync(
        TerminalSize size,
        CancellationToken cancellationToken = default
    )
    {
        if (!_hasTerminal)
            throw new InvalidOperationException(
                "The process has no terminal. Set ExecOptions.Terminal to start it with one."
            );
        return SendAsync(ExecRequests.ToMessage(size, nameof(size)).Encode(), cancellationToken);
    }

    internal Task SendStdinAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct) =>
        _stdinWindow.SendAsync(chunk, ct);

    internal async ValueTask CloseStdinAsync()
    {
        if (_stdinClosed || HasExited)
            return;
        _stdinClosed = true;
        try
        {
            // The agent always reads, so this takes long only when the guest itself has stopped working.
            using CancellationTokenSource timeout = new(CloseStdinTimeout);
            await SendAsync(Frames.Empty(FrameType.CloseStdin), timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception e)
            when (e
                    is InvalidOperationException
                        or OperationCanceledException
                        or LinuxVmException
                        or ObjectDisposedException
            ) { }
    }

    /// <summary>Throws if the process has ended. If it has no exit code, that is the reason why, such as a crash.</summary>
    private async Task ThrowIfEndedAsync()
    {
        if (!HasExited)
            return;
        await _exited.Task.ConfigureAwait(false);
        throw new InvalidOperationException("The process has exited.");
    }

    private async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        await ThrowIfEndedAsync().ConfigureAwait(false);
        try
        {
            await _frames.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        catch (Exception e)
            when (e is IOException or ObjectDisposedException
                || (e is OperationCanceledException && !ct.IsCancellationRequested)
            )
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            await ThrowIfEndedAsync().ConfigureAwait(false);
            throw await _vm.FailureAsync(e).ConfigureAwait(false);
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _frames.ReadAsync(_callCts.Token).ConfigureAwait(false) is { } f)
            {
                switch (f.Type)
                {
                    case FrameType.Started:
                        _started.TrySetResult(Frames.ReadInt(f.Payload));
                        break;
                    case FrameType.StdinTaken:
                        _stdinWindow.Taken(Frames.ReadUInt(f.Payload));
                        break;
                    case FrameType.Stdout:
                        await _stdout
                            .WriteChunkAsync(f.Payload, _callCts.Token)
                            .ConfigureAwait(false);
                        break;
                    case FrameType.Stderr:
                        await _stderr
                            .WriteChunkAsync(f.Payload, _callCts.Token)
                            .ConfigureAwait(false);
                        break;
                    case FrameType.Exited:
                        await CompleteExitAsync(Exited.Decode(f.Payload)).ConfigureAwait(false);
                        return;
                    case FrameType.Error:
                        throw new AgentException(Frames.ReadError(f.Payload));
                    default:
                        throw new InvalidDataException(
                            $"Unexpected frame type {f.Type} from the guest agent."
                        );
                }
            }
            throw new IOException(
                "The agent closed the process's connection without an exit code."
            );
        }
        catch (Exception e)
        {
            await FailAsync(e).ConfigureAwait(false);
        }
    }

    /// <summary>The Exited frame: the last one of a process.</summary>
    private async Task CompleteExitAsync(Exited exited)
    {
        if (exited.Error.Length > 0)
            throw new ProcessStartException(
                $"Could not start {_name}: {exited.Error.TrimEnd('.')}.",
                exited.ExitCode
            );
        _stdout.Complete();
        _stderr.Complete();
        _started.TrySetResult(0);
        // Before the caller learns of the exit, so it finds the exit recorded.
        _measurement?.Exited(exited.ExitCode);
        _exited.TrySetResult(exited.ExitCode);
        _stdinWindow.ReleaseWriters();
        // The agent keeps its end open until ours closes, so nothing it sent can be lost.
        await _frames.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>No exit code will come: fails the streams and whoever waits for the start or the exit.</summary>
    private async Task FailAsync(Exception e)
    {
        Exception error;
        if (_disposed != 0 && !_vm.Gone.IsCancellationRequested)
        {
            error = new ObjectDisposedException(
                nameof(IVmProcess),
                "The process was disposed before it exited, so it was killed."
            );
            _measurement?.Killed();
        }
        else
        {
            error = e as ProcessStartException ?? await _vm.FailureAsync(e).ConfigureAwait(false);
            _measurement?.Failed(error);
        }
        _stdout.Complete(error);
        _stderr.Complete(error);
        _started.TrySetException(error);
        if (_exited.TrySetException(error))
            _stdinWindow.ReleaseWriters();
    }

    /// <summary>Kills the process group if it is still running: the agent does that when the connection closes.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (!HasExited)
            await _callCts.CancelAsync().ConfigureAwait(false);
        await _frames.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _reader.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        _ = _exited.Task.Exception; // observed
        _ = _started.Task.Exception;
        _callCts.Dispose();
        await _stdout.DisposeAsync().ConfigureAwait(false);
        await _stderr.DisposeAsync().ConfigureAwait(false);
    }
}
