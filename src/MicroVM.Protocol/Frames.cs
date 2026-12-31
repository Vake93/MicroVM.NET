using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace MicroVM.Agent;

/// <summary>
/// The first frame of a call picks which one it is: one of those below 10. Values below 64 go from the host to the agent,
/// the rest from the agent to the host. In a HostCommand call the guest is the caller, so there they go the other way.
/// </summary>
internal enum FrameType : byte
{
    Configure = 1,
    Exec = 2,
    Shutdown = 3,
    Connect = 4,
    ReadFile = 5,
    WriteFile = 6,
    HostCommand = 7,
    Stdin = 10,
    CloseStdin = 11,
    Signal = 12,
    Resize = 13,
    OutputTaken = 14,
    Close = 15,

    Configured = 64,
    ShutdownStarted = 65,
    Started = 66,
    Stdout = 67,
    Stderr = 68,
    Exited = 69,
    StdinTaken = 70,
    Connected = 71,
    CloseStdout = 72,
    Disconnected = 73,
    Closed = 74,
    Error = 127,
}

internal readonly record struct Frame(FrameType Type, byte[] Payload);

/// <summary>
/// Builds one frame: a little-endian u32 length (of the type and payload), a u8 type, then the payload. Integers are
/// little-endian; strings (UTF-8) carry a u32 length.
/// </summary>
internal sealed class FrameWriter(FrameType type, int capacity = 128)
{
    private readonly FrameType _type = type;
    private byte[] _buffer = new byte[Frames.HeaderSize + capacity];
    private int _length = Frames.HeaderSize;

    public FrameWriter Bool(bool value)
    {
        Take(1)[0] = value ? (byte)1 : (byte)0;
        return this;
    }

    public FrameWriter Byte(byte value)
    {
        Take(1)[0] = value;
        return this;
    }

    public FrameWriter U32(uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Take(4), value);
        return this;
    }

    public FrameWriter I32(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(Take(4), value);
        return this;
    }

    public FrameWriter I64(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(Take(8), value);
        return this;
    }

    public FrameWriter String(string value)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        U32((uint)count);
        Encoding.UTF8.GetBytes(value, Take(count));
        return this;
    }

    public FrameWriter Strings(IReadOnlyCollection<string> values)
    {
        U32((uint)values.Count);
        foreach (string value in values)
            String(value);
        return this;
    }

    public ReadOnlyMemory<byte> ToFrame()
    {
        if (_length - Frames.HeaderSize > AgentProtocol.MaxPayload)
            throw new InvalidOperationException(
                $"A frame can carry at most {AgentProtocol.MaxPayload} bytes."
            );
        Frames.WriteHeader(_buffer, _type, _length - Frames.HeaderSize);
        return _buffer.AsMemory(0, _length);
    }

    private Span<byte> Take(int count)
    {
        if (_length + count > _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
        Span<byte> span = _buffer.AsSpan(_length, count);
        _length += count;
        return span;
    }
}

/// <summary>Reads a frame's payload. Running past its end, or <see cref="End"/> with bytes left, is an error.</summary>
internal ref struct FrameReader(ReadOnlySpan<byte> payload)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    private ReadOnlySpan<byte> _rest = payload;

    public bool Bool() =>
        Take(1)[0] switch
        {
            0 => false,
            1 => true,
            byte b => throw new InvalidDataException($"{b} is not a boolean."),
        };

    public byte Byte() => Take(1)[0];

    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

    public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

    public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

    public string String()
    {
        try
        {
            return StrictUtf8.GetString(Take(Length()));
        }
        catch (DecoderFallbackException e)
        {
            throw new InvalidDataException("A string in the frame is not valid UTF-8.", e);
        }
    }

    public List<string> Strings()
    {
        int count = Count();
        List<string> values = new(count);
        for (int i = 0; i < count; i++)
            values.Add(String());
        return values;
    }

    /// <summary>A list's element count. Every element takes at least 4 bytes, so a count can't exceed what is left.</summary>
    public int Count()
    {
        uint count = U32();
        if (count > _rest.Length / 4)
            throw new InvalidDataException("A list in the frame is longer than the frame.");
        return (int)count;
    }

    public readonly void End()
    {
        if (!_rest.IsEmpty)
            throw new InvalidDataException(
                $"The frame has {_rest.Length} bytes after its last field."
            );
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _rest.Length)
            throw new InvalidDataException("The frame is shorter than its fields.");
        ReadOnlySpan<byte> span = _rest[..count];
        _rest = _rest[count..];
        return span;
    }

    private int Length()
    {
        uint length = U32();
        if (length > _rest.Length)
            throw new InvalidDataException("The frame is shorter than its fields.");
        return (int)length;
    }
}

/// <summary>
/// Frames over a stream, for one call. One reader at a time; writers are serialised. Owns the stream, until
/// <see cref="NextAsync"/> gives it to another call.
/// </summary>
internal sealed class FrameStream(Stream stream) : IAsyncDisposable
{
    /// <summary>One read can bring several small frames. The rest of a larger one is read straight into its payload.</summary>
    private const int ReadBufferSize = 16 * 1024;

    private const int MaxSpare = 4;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly byte[] _buffer = GC.AllocateUninitializedArray<byte>(ReadBufferSize);

    /// <summary>Payloads of full output frames, which all have the same size.</summary>
    private readonly ConcurrentQueue<byte[]> _spare = new();

    private int _start; // what was read and not yet returned
    private int _end;

    private bool _sentLast; // guarded by _write
    private int _over; // 1 once disposed, or once NextAsync gave the stream away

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
            int n = await stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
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
            await stream.ReadExactlyAsync(payload.AsMemory(buffered), ct).ConfigureAwait(false);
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
            FrameStream next = new(stream) { _end = _end - _start };
            _buffer.AsSpan(_start, next._end).CopyTo(next._buffer);
            return next;
        }
        finally
        {
            _write.Release();
        }
    }

    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _over, 1) == 0 ? stream.DisposeAsync() : ValueTask.CompletedTask;

    private async Task WriteWholeAsync(ReadOnlyMemory<byte> frame, bool last)
    {
        await _write.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_sentLast || Volatile.Read(ref _over) != 0, this);
            _sentLast = last;
            await stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }
}

/// <summary>The frame header, and frames with no fields, one integer, raw bytes or a message.</summary>
internal static class Frames
{
    /// <summary>A u32 length (of the type and payload), then a u8 type.</summary>
    public const int HeaderSize = 5;

    /// <summary>Where the bytes of a data frame start.</summary>
    public const int DataOffset = HeaderSize;

    public static bool StartsCall(FrameType type) => (byte)type < 10;

    public static void WriteHeader(Span<byte> frame, FrameType type, int payloadLength)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(1 + payloadLength));
        frame[4] = (byte)type;
    }

    public static byte[] Header(FrameType type, int payloadLength)
    {
        byte[] header = new byte[HeaderSize];
        WriteHeader(header, type, payloadLength);
        return header;
    }

    public static (uint Length, FrameType Type) ReadHeader(ReadOnlySpan<byte> header) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(header), (FrameType)header[4]);

    /// <summary>Several frames in one buffer, to send at once.</summary>
    public static ReadOnlyMemory<byte> Join(params ReadOnlySpan<ReadOnlyMemory<byte>> frames)
    {
        int length = 0;
        foreach (ReadOnlyMemory<byte> frame in frames)
            length += frame.Length;
        byte[] joined = new byte[length];
        Span<byte> rest = joined;
        foreach (ReadOnlyMemory<byte> frame in frames)
        {
            frame.Span.CopyTo(rest);
            rest = rest[frame.Length..];
        }
        return joined;
    }

    public static ReadOnlyMemory<byte> Empty(FrameType type) => new FrameWriter(type, 0).ToFrame();

    public static ReadOnlyMemory<byte> Int(FrameType type, int value) =>
        new FrameWriter(type, 4).I32(value).ToFrame();

    public static ReadOnlyMemory<byte> UInt(FrameType type, uint value) =>
        new FrameWriter(type, 4).U32(value).ToFrame();

    /// <summary>Stdin, stdout or stderr: the payload is the bytes themselves, with no length.</summary>
    public static ReadOnlyMemory<byte> Data(FrameType type, ReadOnlySpan<byte> data)
    {
        if (data.Length > AgentProtocol.MaxChunk)
            throw new ArgumentOutOfRangeException(nameof(data), "A chunk is at most 64 KiB.");
        byte[] frame = new byte[DataOffset + data.Length];
        data.CopyTo(frame.AsSpan(DataOffset));
        return DataInPlace(type, frame, data.Length);
    }

    /// <summary>The same without a copy: the bytes are already in the buffer, at <see cref="DataOffset"/>.</summary>
    public static ReadOnlyMemory<byte> DataInPlace(FrameType type, byte[] buffer, int count)
    {
        WriteHeader(buffer, type, count);
        return buffer.AsMemory(0, DataOffset + count);
    }

    public static ReadOnlyMemory<byte> Error(string message) => String(FrameType.Error, message);

    public static ReadOnlyMemory<byte> String(FrameType type, string value) =>
        new FrameWriter(type).String(value).ToFrame();

    public static void ReadEmpty(ReadOnlySpan<byte> payload) => new FrameReader(payload).End();

    public static int ReadInt(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        int value = r.I32();
        r.End();
        return value;
    }

    public static uint ReadUInt(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        uint value = r.U32();
        r.End();
        return value;
    }

    public static string ReadError(ReadOnlySpan<byte> payload) => ReadString(payload);

    public static string ReadString(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        string value = r.String();
        r.End();
        return value;
    }
}
