using System.Text;
using Google.Protobuf;
using Grpc.Core;
using MicroVM.Agent.V1;

namespace MicroVM;

/// <summary>One guest process: one Exec call to the agent. Disposing it before it exits kills its process group.</summary>
internal sealed class AgentProcess : VmProcess
{
    readonly RunningVm _vm;
    readonly CancellationTokenSource _callCts;
    readonly AsyncDuplexStreamingCall<ExecInput, ExecOutput> _call;
    readonly SemaphoreSlim _send = new(1, 1);
    readonly OutputStream _stdout;
    readonly OutputStream _stderr;
    readonly InputStream _stdin;
    readonly TaskCompletionSource<int> _started = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    readonly TaskCompletionSource<int> _exited = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    Task _reader = Task.CompletedTask;
    bool _stdinClosed;
    int _disposed;

    public int Pid { get; private set; }

    AgentProcess(RunningVm vm, GuestAgent.GuestAgentClient client, bool dropUnreadOutput)
    {
        _vm = vm;
        _callCts = CancellationTokenSource.CreateLinkedTokenSource(vm.Gone);
        _call = client.Exec(cancellationToken: _callCts.Token);
        _stdout = new OutputStream(dropUnreadOutput);
        _stderr = new OutputStream(dropUnreadOutput);
        _stdin = new InputStream(this);
    }

    public static async Task<AgentProcess> StartAsync(
        RunningVm vm,
        GuestAgent.GuestAgentClient client,
        ExecStart start,
        bool dropUnreadOutput,
        CancellationToken ct
    )
    {
        AgentProcess p = new(vm, client, dropUnreadOutput);
        try
        {
            p._reader = p.ReadAsync();
            await p.SendAsync(new ExecInput { Start = start }, ct).ConfigureAwait(false);
            p.Pid = await p._started.Task.WaitAsync(ct).ConfigureAwait(false);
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

    public long DroppedOutputBytes => _stdout.DroppedBytes + _stderr.DroppedBytes;

    public override Task<int> WaitForExitAsync(CancellationToken ct = default) =>
        _exited.Task.WaitAsync(ct);

    public bool HasExited => _exited.Task.IsCompleted;

    public override Task SignalAsync(int signal, CancellationToken ct = default)
    {
        if (signal is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(signal), signal, "Signals are 1 to 64.");
        return SendAsync(new ExecInput { Signal = signal }, ct);
    }

    internal Task SendStdinAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct) =>
        SendAsync(new ExecInput { Stdin = ByteString.CopyFrom(chunk.Span) }, ct);

    internal async ValueTask CloseStdinAsync()
    {
        if (_stdinClosed || HasExited)
            return;
        _stdinClosed = true;
        try
        {
            await SendAsync(new ExecInput { CloseStdin = true }, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e)
            when (e
                    is RpcException
                        or InvalidOperationException
                        or OperationCanceledException
                        or LinuxVmException
                        or ObjectDisposedException
            ) { }
    }

    async Task SendAsync(ExecInput message, CancellationToken ct)
    {
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            await _call.RequestStream.WriteAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception e)
            when (e is RpcException or IOException
                || (e is OperationCanceledException && !ct.IsCancellationRequested)
            )
        {
            throw await _vm.FailureAsync(e).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (HasExited)
        {
            throw new InvalidOperationException("The process has exited.");
        }
        finally
        {
            _send.Release();
        }
    }

    async Task ReadAsync()
    {
        try
        {
            IAsyncStreamReader<ExecOutput> responses = _call.ResponseStream;
            while (await responses.MoveNext(CancellationToken.None).ConfigureAwait(false))
            {
                ExecOutput m = responses.Current;
                switch (m.OutputCase)
                {
                    case ExecOutput.OutputOneofCase.Started:
                        _started.TrySetResult(m.Started.Pid);
                        break;
                    case ExecOutput.OutputOneofCase.Stdout:
                        await _stdout
                            .WriteChunkAsync(m.Stdout.Memory, _callCts.Token)
                            .ConfigureAwait(false);
                        break;
                    case ExecOutput.OutputOneofCase.Stderr:
                        await _stderr
                            .WriteChunkAsync(m.Stderr.Memory, _callCts.Token)
                            .ConfigureAwait(false);
                        break;
                    case ExecOutput.OutputOneofCase.Exited:
                        if (m.Exited.Error.Length > 0)
                            await _stderr
                                .WriteChunkAsync(
                                    Encoding.UTF8.GetBytes($"microvm: {m.Exited.Error}\n"),
                                    _callCts.Token
                                )
                                .ConfigureAwait(false);
                        _stdout.Complete();
                        _stderr.Complete();
                        _started.TrySetResult(0);
                        _exited.TrySetResult(m.Exited.ExitCode);
                        return;
                }
            }
            throw new RpcException(
                new Status(
                    StatusCode.Internal,
                    "The agent ended the process stream without an exit code."
                )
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

    /// <summary>Kills the process group if it is still running (the agent does that when the call is cancelled).</summary>
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (!HasExited)
            await _callCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _reader.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
        _ = _exited.Task.Exception; // observed
        _ = _started.Task.Exception;
        _call.Dispose();
        _callCts.Dispose();
        _send.Dispose();
        await _stdout.DisposeAsync().ConfigureAwait(false);
        await _stderr.DisposeAsync().ConfigureAwait(false);
    }
}
