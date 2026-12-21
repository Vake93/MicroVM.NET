using System.Threading.Channels;

namespace MicroVM;

/// <summary>
/// A read-only stream fed with chunks from the agent. Bounded: a writer waits when <see cref="Capacity"/> chunks are
/// unread, or, when <c>dropWhenFull</c>, drops the chunk and counts it (used for the main process, whose output may
/// never be read and must not stall the application).
/// </summary>
internal sealed class OutputStream(bool dropWhenFull) : Stream
{
    /// <summary>Chunks are at most 64 KiB, so at most 1 MiB is buffered.</summary>
    public const int Capacity = 16;

    readonly Channel<ReadOnlyMemory<byte>> _chunks = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(Capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        }
    );
    ReadOnlyMemory<byte> _current;
    long _dropped;

    /// <summary>Bytes discarded because nobody read them in time. Only with dropWhenFull.</summary>
    public long DroppedBytes => Interlocked.Read(ref _dropped);

    internal async ValueTask WriteChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        if (dropWhenFull)
        {
            if (!_chunks.Writer.TryWrite(chunk))
                Interlocked.Add(ref _dropped, chunk.Length);
            return;
        }
        try
        {
            await _chunks.Writer.WriteAsync(chunk, ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException) { } // the reader disposed the stream: discard
    }

    internal void Complete(Exception? error = null) => _chunks.Writer.TryComplete(error);

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        if (buffer.Length == 0)
            return 0;
        while (_current.IsEmpty)
        {
            try
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
            }
            catch (ChannelClosedException e) when (e.InnerException is not null)
            {
                throw e.InnerException;
            }
            _chunks.Reader.TryRead(out _current);
        }
        var n = Math.Min(buffer.Length, _current.Length);
        _current.Span[..n].CopyTo(buffer.Span);
        _current = _current[n..];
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
        // The reader is gone: let the writer discard from now on instead of waiting.
        if (disposing)
            _chunks.Writer.TryComplete();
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
            var n = Math.Min(buffer.Length, Agent.V1.AgentProtocol.MaxChunk);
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
