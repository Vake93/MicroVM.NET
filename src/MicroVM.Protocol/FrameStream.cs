using System.Collections.Concurrent;

namespace MicroVM.Agent;

/// <summary>
/// Frames over a stream, for one call. One reader at a time; writers are serialised. Owns the stream, until
/// <see cref="NextAsync"/> gives it to another call.
/// </summary>
internal sealed class FrameStream : IAsyncDisposable
{
    /// <summary>One read can bring several small frames. The rest of a larger one is read straight into its payload.</summary>
    private const int ReadBufferSize = 16 * 1024;

    private const int MaxSpare = 4;
    private readonly Stream _stream;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly byte[] _buffer; // goes to the next call together with the stream

    /// <summary>Payloads of full output frames, which all have the same size.</summary>
    private readonly ConcurrentQueue<byte[]> _spare = new();

    private int _start; // what was read and not yet returned
    private int _end;

    private bool _sentLast; // guarded by _write
    private int _over; // 1 once disposed, or once NextAsync gave the stream away

    public FrameStream(Stream stream)
        : this(stream, GC.AllocateUninitializedArray<byte>(ReadBufferSize)) { }

    private FrameStream(Stream stream, byte[] buffer)
    {
        _stream = stream;
        _buffer = buffer;
    }

    /// <summary>
    /// Sends one frame, or several in one buffer. <paramref name="ct"/> cancels only the wait: they still go out whole,
    /// because after half a frame the other side would misread every later one. So don't reuse the memory after a
    /// cancellation. After the <paramref name="last"/> one, a write throws <see cref="ObjectDisposedException"/>.
    /// </summary>
    public async Task WriteAsync(
        ReadOnlyMemory<byte> frame,
        CancellationToken ct,
        bool last = false
    )
    {
        ct.ThrowIfCancellationRequested();
        Task write = WriteWholeAsync(frame, last);
        try
        {
            await write.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            write.ObserveFault();
            throw;
        }
    }

    /// <summary>The next frame, or null if the stream ended between frames.</summary>
    public async ValueTask<Frame?> ReadAsync(CancellationToken ct)
    {
        while (_end - _start < Frames.HeaderSize)
        {
            _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
            _end -= _start;
            _start = 0;
            int n = await _stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
            if (n == 0)
                return _end == 0
                    ? null
                    : throw new EndOfStreamException("The connection ended inside a frame.");
            _end += n;
        }
        (uint length, FrameType type) = Frames.ReadHeader(_buffer.AsSpan(_start));
        if (length is 0 or > AgentProtocol.MaxPayload + 1)
            throw new InvalidDataException(
                $"Bad frame length {length}: the other side doesn't speak this protocol."
            );
        _start += Frames.HeaderSize;
        int size = (int)length - 1;
        if (size != AgentProtocol.OutputChunk || !_spare.TryDequeue(out byte[]? payload))
            payload = GC.AllocateUninitializedArray<byte>(size);
        int buffered = Math.Min(payload.Length, _end - _start);
        _buffer.AsSpan(_start, buffered).CopyTo(payload);
        _start += buffered;
        if (buffered < payload.Length)
            await _stream.ReadExactlyAsync(payload.AsMemory(buffered), ct).ConfigureAwait(false);
        return new Frame(type, payload);
    }

    /// <summary>
    /// Takes back a payload from <see cref="ReadAsync"/>, which a later frame then overwrites. Optional: it saves a large
    /// allocation for each frame of a long output.
    /// </summary>
    public void Reuse(byte[] payload)
    {
        if (payload.Length == AgentProtocol.OutputChunk && _spare.Count < MaxSpare)
            _spare.Enqueue(payload);
    }

    /// <summary>
    /// Once a call has read and sent its last frame: the same stream for another call. This object sends nothing more,
    /// so a late frame can't end up in that call. null if the stream is closed, or if a write is still going on after
    /// <paramref name="wait"/>.
    /// </summary>
    public async ValueTask<FrameStream?> NextAsync(TimeSpan wait = default)
    {
        if (!await _write.WaitAsync(wait).ConfigureAwait(false))
            return null;
        try
        {
            if (Interlocked.Exchange(ref _over, 1) != 0)
                return null;
            return new FrameStream(_stream, _buffer) { _start = _start, _end = _end };
        }
        finally
        {
            _write.Release();
        }
    }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _over, 1) == 0 ? _stream.DisposeAsync() : ValueTask.CompletedTask;

    private async Task WriteWholeAsync(ReadOnlyMemory<byte> frame, bool last)
    {
        await _write.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_sentLast || Volatile.Read(ref _over) != 0, this);
            _sentLast = last;
            await _stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }
}
