using System.Net.Sockets;
using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// One Connect call to the agent. Once connected, every failure is an <see cref="IOException"/>, as users of a
/// <see cref="Stream"/> expect; its inner exception says more.
/// </summary>
internal sealed class AgentConnection : Stream
{
    /// <summary>For the agent to confirm that it has all that was written. Normally that takes less than a millisecond.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private readonly LinuxVm _vm;
    private readonly FrameStream _frames;
    private readonly SendWindow _window;
    private readonly OutputStream _received;
    private readonly CancellationTokenRegistration _onStopping;
    private readonly TaskCompletionSource _connected = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>Set once the reader has ended.</summary>
    private readonly TaskCompletionSource _over = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private volatile Exception? _failure;
    private volatile bool _closed; // both sides have sent their last frame
    private int _writesCompleted;
    private int _disposed;

    private AgentConnection(LinuxVm vm, FrameStream frames)
    {
        _vm = vm;
        _frames = frames;
        _received = new OutputStream(dropWhenFull: false, frames.Reuse);
        _onStopping = vm.Stopping.Register(_received.VmIsStopping);
        _window = new SendWindow(SendAsync);
        _connected.Task.ObserveFault(); // nobody awaits it after a cancellation
    }

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public static async Task<AgentConnection> OpenAsync(LinuxVm vm, int port, CancellationToken ct)
    {
        FrameStream frames = await vm.ConnectAgentAsync(ct).ConfigureAwait(false);
        AgentConnection c = new(vm, frames);
        try
        {
            _ = c.ReadFramesAsync(port);
            await c.SendAsync(Frames.UInt(FrameType.Connect, (uint)port), ct).ConfigureAwait(false);
            await c._connected.Task.WaitAsync(ct).ConfigureAwait(false);
            return c;
        }
        catch (IOException e)
        {
            // The send failed. The reader may not know why yet; the send's own error then has it.
            Exception why = c._failure ?? e.InnerException ?? e;
            await c.DisposeAsync().ConfigureAwait(false);
            throw why;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task CompleteWritesAsync(CancellationToken ct)
    {
        ThrowIfUnusable();
        if (Interlocked.Exchange(ref _writesCompleted, 1) == 0)
            await SendAsync(Frames.Empty(FrameType.CloseStdin), ct).ConfigureAwait(false);
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        ThrowIfUnusable();
        if (_writesCompleted != 0)
            throw new InvalidOperationException("CompleteWritesAsync was already called.");
        while (!buffer.IsEmpty)
        {
            int n = Math.Min(buffer.Length, AgentProtocol.OutputChunk);
            await _window.SendAsync(buffer[..n], cancellationToken).ConfigureAwait(false);
            buffer = buffer[n..];
        }
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return _received.ReadAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>Every write goes out at once.</summary>
    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            CloseAsync().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    /// <summary>Runs until the connection is over. Never throws.</summary>
    private async Task ReadFramesAsync(int port)
    {
        try
        {
            while (await _frames.ReadAsync(_vm.Gone).ConfigureAwait(false) is { } f)
            {
                switch (f.Type)
                {
                    case FrameType.Connected:
                        Frames.ReadEmpty(f.Payload);
                        _connected.TrySetResult();
                        break;
                    case FrameType.Stdout:
                        await _received.WriteChunkAsync(f.Payload, _vm.Gone).ConfigureAwait(false);
                        break;
                    case FrameType.CloseStdout:
                        Frames.ReadEmpty(f.Payload);
                        _received.Complete();
                        ConfirmOutput();
                        break;
                    case FrameType.StdinTaken:
                        _window.Taken(Frames.ReadUInt(f.Payload));
                        break;
                    case FrameType.Disconnected:
                        ConfirmOutput();
                        Fail(ToException(Disconnected.Decode(f.Payload), port));
                        return;
                    case FrameType.Closed when _disposed != 0:
                        Frames.ReadEmpty(f.Payload);
                        _closed = true;
                        Fail(new ObjectDisposedException(nameof(VmConnection)));
                        return;
                    case FrameType.Error:
                        throw new AgentException(Frames.ReadError(f.Payload));
                    default:
                        throw new InvalidDataException(
                            $"Unexpected frame type {f.Type} from the guest agent."
                        );
                }
            }
            throw new IOException("The agent closed the connection.");
        }
        catch (Exception e)
        {
            Fail(
                _disposed != 0
                    ? new ObjectDisposedException(nameof(VmConnection))
                    : await _vm.FailureAsync(e).ConfigureAwait(false)
            );
            // A write to a guest that has halted may never end by itself.
            await _frames.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>A stop of the VM waits for this, so the last output isn't lost.</summary>
    private void ConfirmOutput() =>
        _frames
            .WriteAsync(Frames.Empty(FrameType.OutputTaken), CancellationToken.None)
            .ObserveFault();

    private Exception ToException(Disconnected disconnected, int port)
    {
        string why = GuestText.Clean(disconnected.Message);
        return _connected.Task.IsCompleted
            ? new IOException(
                $"The connection to port {port} in the guest broke: {why}",
                new SocketException(disconnected.SocketError)
            )
            : new SocketException(
                disconnected.SocketError,
                $"Could not connect to port {port} in the guest: {why}"
            );
    }

    /// <summary>The connection is over, so whoever waits for it hears why. Called once.</summary>
    private void Fail(Exception e)
    {
        _failure = e;
        _received.Complete(e as IOException ?? new IOException(e.Message, e));
        _connected.TrySetException(e);
        _window.ReleaseWriters();
        _over.TrySetResult();
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_failure is { } failure)
            throw new IOException(failure.Message, failure.InnerException ?? failure);
    }

    private async Task SendAsync(ReadOnlyMemory<byte> frame)
    {
        ThrowIfUnusable();
        try
        {
            await _frames.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            ThrowIfUnusable();
            Exception why = await _vm.FailureAsync(e).ConfigureAwait(false);
            throw new IOException(why.Message, why);
        }
    }

    /// <summary><paramref name="ct"/> ends only the wait: the frame still goes out.</summary>
    private async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        Task send = SendAsync(frame);
        send.ObserveFault(); // nobody awaits it after a cancellation
        await send.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _onStopping.DisposeAsync().ConfigureAwait(false);
        // Not as an end of the data, which a read still waiting would take it for.
        _received.Complete(new ObjectDisposedException(nameof(VmConnection)));
        await _received.DisposeAsync().ConfigureAwait(false); // so the reader waits for nobody
        if (_connected.Task.IsCompletedSuccessfully && _failure is null)
            await FinishWritesAsync().ConfigureAwait(false);
        if (_closed)
            await _vm.Connections.ReturnAsync(_frames).ConfigureAwait(false);
        else
            await _frames.DisposeAsync().ConfigureAwait(false); // which ends the reader
    }

    /// <summary>
    /// Waits until the agent has all that was written. If the agent sent something after the socket is closed, OpenVMM
    /// would drop the connection with what is still on its way.
    /// </summary>
    private async Task FinishWritesAsync()
    {
        using CancellationTokenSource timeout = new(CloseTimeout, _vm.Clock);
        try
        {
            await _frames
                .WriteAsync(Frames.Empty(FrameType.Close), timeout.Token, last: true)
                .ConfigureAwait(false);
            await _over.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e)
            when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }
}
