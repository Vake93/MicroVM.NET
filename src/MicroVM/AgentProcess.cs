using System.Text;
using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// One guest process: one Exec connection to the agent. Disposing it before the process exits closes the connection,
/// and the agent kills the process group.
/// </summary>
internal sealed class AgentProcess : VmProcess
{
    readonly RunningVm _vm;
    readonly FrameStream _frames;
    readonly CancellationTokenSource _callCts;
    readonly OutputStream _stdout;
    readonly OutputStream _stderr;
    readonly InputStream _stdin;
    readonly TaskCompletionSource<int> _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    readonly TaskCompletionSource<int> _exited = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    readonly bool _hasTerminal;
    Task _reader = Task.CompletedTask;
    bool _stdinClosed;
    int _disposed;

    AgentProcess(RunningVm vm, FrameStream frames, bool dropUnreadOutput, bool hasTerminal)
    {
        _vm = vm;
        _frames = frames;
        _hasTerminal = hasTerminal;
        _callCts = CancellationTokenSource.CreateLinkedTokenSource(vm.Gone);
        _stdout = new OutputStream(dropUnreadOutput);
        _stderr = new OutputStream(dropUnreadOutput);
        _stdin = new InputStream(this);
    }

    public static async Task<AgentProcess> StartAsync(
        RunningVm vm,
        ExecStart start,
        bool dropUnreadOutput,
        CancellationToken ct
    )
    {
        FrameStream frames = await vm.ConnectAgentAsync(ct).ConfigureAwait(false);
        AgentProcess p = new(vm, frames, dropUnreadOutput, start.Terminal is not null);
        try
        {
            p._reader = p.ReadAsync();
            await p.SendAsync(start.Encode(), ct).ConfigureAwait(false);
            await p._started.Task.WaitAsync(ct).ConfigureAwait(false);
            return p;
        }
        catch
        {
            await p.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public override Stream StandardInput => _stdin;
    public override Stream StandardOutput => _stdout;
    public override Stream StandardError => _stderr;

    public override Task<int> WaitForExitAsync(CancellationToken ct = default) =>
        _exited.Task.WaitAsync(ct);

    public bool HasExited => _exited.Task.IsCompleted;

    public override Task SignalAsync(int signal, CancellationToken ct = default)
    {
        if (signal is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(signal), signal, "Signals are 1 to 64.");
        return SendAsync(Frames.Int(FrameType.Signal, signal), ct);
    }

    public override Task ResizeTerminalAsync(TerminalSize size, CancellationToken ct = default)
    {
        if (!_hasTerminal)
            throw new InvalidOperationException(
                "The process has no terminal. Set ExecOptions.Terminal to start it with one."
            );
        return SendAsync(ExecRequests.ToMessage(size, nameof(size)).Encode(), ct);
    }

    internal Task SendStdinAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct) =>
        SendAsync(Frames.Data(FrameType.Stdin, chunk.Span), ct);

    internal async ValueTask CloseStdinAsync()
    {
        if (_stdinClosed || HasExited)
            return;
        _stdinClosed = true;
        try
        {
            await SendAsync(Frames.Empty(FrameType.CloseStdin), CancellationToken.None)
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

    async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (HasExited)
            throw new InvalidOperationException("The process has exited.");
        try
        {
            await _frames.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        catch (Exception e)
            when (e is IOException
                || (e is OperationCanceledException && !ct.IsCancellationRequested)
            )
        {
            if (HasExited)
                throw new InvalidOperationException("The process has exited.");
            throw await _vm.FailureAsync(e).ConfigureAwait(false);
        }
    }

    async Task ReadAsync()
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
                        Exited exited = Exited.Decode(f.Payload);
                        if (exited.Error.Length > 0)
                            await _stderr
                                .WriteChunkAsync(
                                    Encoding.UTF8.GetBytes($"microvm: {exited.Error}\n"),
                                    _callCts.Token
                                )
                                .ConfigureAwait(false);
                        _stdout.Complete();
                        _stderr.Complete();
                        _started.TrySetResult(0);
                        _exited.TrySetResult(exited.ExitCode);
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
            Exception error =
                _disposed != 0 && !_vm.Gone.IsCancellationRequested
                    ? new ObjectDisposedException(
                        nameof(VmProcess),
                        "The process was disposed before it exited, so it was killed."
                    )
                    : await _vm.FailureAsync(e).ConfigureAwait(false);
            _stdout.Complete(error);
            _stderr.Complete(error);
            _started.TrySetException(error);
            _exited.TrySetException(error);
        }
    }

    /// <summary>Kills the process group if it is still running: the agent does that when the connection closes.</summary>
    public override async ValueTask DisposeAsync()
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
