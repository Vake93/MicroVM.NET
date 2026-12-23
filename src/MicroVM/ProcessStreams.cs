using System.Diagnostics;
using System.Threading.Channels;

namespace MicroVM;

/// <summary>
/// A read-only stream fed with chunks from the agent. Bounded by <see cref="Capacity"/>: a writer waits while it is
/// full or, when <c>dropWhenFull</c>, drops the chunk (used for the main process, whose output may never be read and
/// must not stall the application). One reader and one writer.
/// </summary>
internal sealed class OutputStream(bool dropWhenFull) : Stream
{
    /// <summary>Unread bytes, where each chunk also counts <see cref="ChunkOverhead"/>.</summary>
    public const int Capacity = 1024 * 1024;

    /// <summary>About what a chunk costs besides its bytes, so many tiny chunks can't use far more than the capacity.</summary>
    const int ChunkOverhead = 64;

    readonly Channel<ReadOnlyMemory<byte>> _chunks = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
    );
    readonly SemaphoreSlim _spaceFreed = new(0, 1);
    ReadOnlyMemory<byte> _current;
    int _unread;
    bool _dropped;
    volatile bool _closed;

    bool IsFull => Volatile.Read(ref _unread) >= Capacity;

    internal async ValueTask WriteChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        if (dropWhenFull && IsFull)
        {
            if (!_dropped)
                Trace.TraceWarning(
                    "microvm: the main process's output isn't being read, so some of it is discarded."
                );
            _dropped = true;
            return;
        }
        while (IsFull && !_closed)
            await _spaceFreed.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Add(ref _unread, chunk.Length + ChunkOverhead);
        _chunks.Writer.TryWrite(chunk); // false once the reader disposed the stream: discard
    }

    internal void Complete(Exception? error = null) => _chunks.Writer.TryComplete(error);

    /// <summary>The next chunk as it arrived, without a copy; empty at the end.</summary>
    internal async ValueTask<ReadOnlyMemory<byte>> ReadChunkAsync(CancellationToken ct)
    {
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

    void SignalSpace()
    {
        if (_spaceFreed.CurrentCount == 0)
            try
            {
                _spaceFreed.Release();
            }
            catch (SemaphoreFullException) { } // already signalled
    }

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

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}

/// <summary>A write-only stream to the guest process's stdin. Disposing it closes the process's stdin.</summary>
internal sealed class InputStream(AgentProcess process) : Stream
{
    int _closed;

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(_closed != 0, this);
        while (!buffer.IsEmpty)
        {
            int n = Math.Min(buffer.Length, Agent.AgentProtocol.MaxChunk);
            await process.SendStdinAsync(buffer[..n], cancellationToken).ConfigureAwait(false);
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
            await process.CloseStdinAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
            process.CloseStdinAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
