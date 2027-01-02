using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace MicroVM;

/// <summary>
/// A stream of chunks from the agent, one reader and one writer. When full (<see cref="Capacity"/>) the writer waits,
/// or with <c>dropWhenFull</c> drops the chunk: for the main process, whose output may never be read. <c>reuse</c> gets
/// the array of each chunk that was copied out whole, or dropped.
/// </summary>
internal sealed class OutputStream(bool dropWhenFull, Action<byte[]>? reuse = null) : Stream
{
    /// <summary>Unread bytes, where each chunk also counts <see cref="ChunkOverhead"/>.</summary>
    public const int Capacity = 1024 * 1024;

    /// <summary>
    /// The capacity once the VM is stopping. What the guest still holds of a program's output then arrives at once, however
    /// slowly the app reads: Linux buffers up to about 10 MB, and powers off soon after the program has exited.
    /// </summary>
    public const int CapacityOfStoppingVm = 16 * 1024 * 1024;

    /// <summary>About what a chunk costs besides its bytes, so many tiny chunks can't use far more than the capacity.</summary>
    private const int ChunkOverhead = 64;

    private readonly Channel<ReadOnlyMemory<byte>> _chunks = Channel.CreateUnbounded<
        ReadOnlyMemory<byte>
    >(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly SemaphoreSlim _spaceFreed = new(0, 1);
    private ReadOnlyMemory<byte> _current;
    private volatile int _capacity = Capacity;
    private int _unread;
    private bool _dropped;
    private volatile bool _closed;
    private int _reading;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Runs once, when somebody first wants data.</summary>
    internal Action? BeforeFirstRead { get; init; }

    private bool IsFull => Volatile.Read(ref _unread) >= _capacity;

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        if (buffer.Length == 0)
            return 0;
        ReadOnlyMemory<byte> chunk = await ReadChunkAsync(cancellationToken).ConfigureAwait(false);
        int n = Math.Min(buffer.Length, chunk.Length);
        chunk.Span[..n].CopyTo(buffer.Span);
        _current = chunk[n..];
        if (n > 0 && _current.IsEmpty)
            Reuse(chunk);
        return n;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    internal async ValueTask WriteChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        if (dropWhenFull && IsFull)
        {
            if (!_dropped)
                Trace.TraceWarning(
                    "microvm: the main process's output isn't being read, so some of it is discarded."
                );
            _dropped = true;
            Reuse(chunk);
            return;
        }
        while (IsFull && !_closed)
            await _spaceFreed.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Add(ref _unread, chunk.Length + ChunkOverhead);
        _chunks.Writer.TryWrite(chunk); // false once the reader disposed the stream: discard
    }

    /// <summary>From now on the writer waits at <see cref="CapacityOfStoppingVm"/>.</summary>
    internal void VmIsStopping()
    {
        _capacity = CapacityOfStoppingVm;
        SignalSpace();
    }

    internal void Complete(Exception? error = null) => _chunks.Writer.TryComplete(error);

    /// <summary>The next chunk as it arrived, without a copy; empty at the end.</summary>
    internal async ValueTask<ReadOnlyMemory<byte>> ReadChunkAsync(CancellationToken ct)
    {
        if (BeforeFirstRead is not null && Interlocked.Exchange(ref _reading, 1) == 0)
            BeforeFirstRead();
        while (_current.IsEmpty)
        {
            if (!_chunks.Reader.TryRead(out _current))
            {
                if (!await _chunks.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    return default;
                continue;
            }
            Interlocked.Add(ref _unread, -(_current.Length + ChunkOverhead));
            SignalSpace();
        }
        ReadOnlyMemory<byte> chunk = _current;
        _current = default;
        return chunk;
    }

    /// <summary>
    /// All that is left, as UTF-8. Over <paramref name="cap"/> bytes it cancels <paramref name="onTooBig"/> and throws;
    /// <paramref name="name"/> says which stream in the message.
    /// </summary>
    internal async Task<string> ReadTextAsync(
        int cap,
        string name,
        CancellationTokenSource onTooBig
    )
    {
        List<ReadOnlyMemory<byte>> chunks = [];
        int length = 0;
        while (
            await ReadChunkAsync(onTooBig.Token).ConfigureAwait(false) is { IsEmpty: false } chunk
        )
        {
            length += chunk.Length;
            if (length > cap)
            {
                await onTooBig.CancelAsync().ConfigureAwait(false);
                throw new LinuxVmException(
                    $"The command wrote more than {cap / (1024 * 1024)} MiB to {name}, so it was killed. Use StartProcessAsync to stream large output."
                );
            }
            chunks.Add(chunk);
        }
        if (chunks.Count == 1)
            return Encoding.UTF8.GetString(chunks[0].Span);
        // Joined before decoding: a character can be split between two chunks.
        byte[] joined = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            int at = 0;
            foreach (ReadOnlyMemory<byte> chunk in chunks)
            {
                chunk.Span.CopyTo(joined.AsSpan(at));
                at += chunk.Length;
            }
            return Encoding.UTF8.GetString(joined, 0, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(joined);
        }
    }

    protected override void Dispose(bool disposing)
    {
        // The reader is gone: the writer discards from now on, instead of waiting.
        if (disposing)
        {
            _closed = true;
            _chunks.Writer.TryComplete();
            SignalSpace();
        }
        base.Dispose(disposing);
    }

    private void Reuse(ReadOnlyMemory<byte> chunk)
    {
        if (MemoryMarshal.TryGetArray(chunk, out ArraySegment<byte> segment))
            if (segment.Array is { } array)
                reuse?.Invoke(array);
    }

    private void SignalSpace()
    {
        if (_spaceFreed.CurrentCount == 0)
            try
            {
                _spaceFreed.Release();
            }
            catch (SemaphoreFullException) { } // already signalled
    }
}

/// <summary>A write-only stream that sends what is written at once, in chunks of at most one frame.</summary>
internal abstract class ChunkedWriteStream : Stream
{
    private int _closed;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(_closed != 0, this);
        while (!buffer.IsEmpty)
        {
            int n = Math.Min(buffer.Length, Agent.AgentProtocol.OutputChunk);
            await SendChunkAsync(buffer[..n], cancellationToken).ConfigureAwait(false);
            buffer = buffer[n..];
        }
    }

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            await CloseAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected abstract Task SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct);

    /// <summary>Called once, when the stream is disposed.</summary>
    protected virtual ValueTask CloseAsync() => ValueTask.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
            CloseAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }
}

/// <summary>The guest process's stdin. Disposing the stream closes it.</summary>
internal sealed class InputStream(AgentProcess process) : ChunkedWriteStream
{
    protected override Task SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct) =>
        process.SendStdinAsync(chunk, ct);

    protected override ValueTask CloseAsync() => process.CloseStdinAsync();
}
