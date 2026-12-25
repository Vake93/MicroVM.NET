using System.Buffers.Binary;
using System.Text;

namespace MicroVM.Agent;

/// <summary>
/// The first frame on a connection picks the call (Configure, Exec or Shutdown). Values below 64 go from the host to
/// the agent, the rest from the agent to the host.
/// </summary>
internal enum FrameType : byte
{
    Configure = 1,
    Exec = 2,
    Shutdown = 3,
    Stdin = 10,
    CloseStdin = 11,
    Signal = 12,
    Resize = 13,

    Configured = 64,
    ShutdownStarted = 65,
    Started = 66,
    Stdout = 67,
    Stderr = 68,
    Exited = 69,
    StdinTaken = 70,
    Error = 127,
}

internal readonly record struct Frame(FrameType Type, byte[] Payload);

/// <summary>
/// Builds one frame: a little-endian u32 length (of the type and payload), a u8 type, then the payload. Integers are
/// little-endian; strings (UTF-8) carry a u32 length.
/// </summary>
internal sealed class FrameWriter
{
    readonly FrameType _type;
    byte[] _buffer;
    int _length = Frames.HeaderSize;

    public FrameWriter(FrameType type, int capacity = 128)
    {
        _type = type;
        _buffer = new byte[Frames.HeaderSize + capacity];
    }

    Span<byte> Take(int count)
    {
        if (_length + count > _buffer.Length)
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
        Span<byte> span = _buffer.AsSpan(_length, count);
        _length += count;
        return span;
    }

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
}

/// <summary>Reads a frame's payload. Running past its end, or <see cref="End"/> with bytes left, is an error.</summary>
internal ref struct FrameReader(ReadOnlySpan<byte> payload)
{
    static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);
    ReadOnlySpan<byte> _rest = payload;

    ReadOnlySpan<byte> Take(int count)
    {
        if (count < 0 || count > _rest.Length)
            throw new InvalidDataException("The frame is shorter than its fields.");
        ReadOnlySpan<byte> span = _rest[..count];
        _rest = _rest[count..];
        return span;
    }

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

    int Length()
    {
        uint length = U32();
        if (length > _rest.Length)
            throw new InvalidDataException("The frame is shorter than its fields.");
        return (int)length;
    }

    public readonly void End()
    {
        if (!_rest.IsEmpty)
            throw new InvalidDataException(
                $"The frame has {_rest.Length} bytes after its last field."
            );
    }
}

/// <summary>Frames over a stream. One reader at a time; writers are serialised. Owns the stream.</summary>
internal sealed class FrameStream(Stream stream) : IAsyncDisposable
{
    readonly SemaphoreSlim _write = new(1, 1);
    readonly byte[] _header = new byte[Frames.HeaderSize];

    /// <summary>
    /// Sends one frame. <paramref name="ct"/> cancels only the wait: the frame still goes out whole, because after half
    /// a frame the other side would misread every later one. So don't reuse the memory after a cancellation.
    /// </summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task write = WriteWholeAsync(frame);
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

    async Task WriteWholeAsync(ReadOnlyMemory<byte> frame)
    {
        await _write.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
            await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>The next frame, or null if the stream ended between frames.</summary>
    public async Task<Frame?> ReadAsync(CancellationToken ct)
    {
        int got = await stream
            .ReadAtLeastAsync(_header, _header.Length, throwOnEndOfStream: false, ct)
            .ConfigureAwait(false);
        if (got == 0)
            return null;
        if (got < _header.Length)
            throw new EndOfStreamException("The connection ended inside a frame.");
        (uint length, FrameType type) = Frames.ReadHeader(_header);
        if (length is 0 or > AgentProtocol.MaxPayload + 1)
            throw new InvalidDataException(
                $"Bad frame length {length}: the other side doesn't speak this protocol."
            );
        byte[] payload = new byte[length - 1];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return new Frame(type, payload);
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}

/// <summary>The frame header, and frames with no fields, one integer, raw bytes or a message.</summary>
internal static class Frames
{
    /// <summary>A u32 length (of the type and payload), then a u8 type.</summary>
    public const int HeaderSize = 5;

    public static void WriteHeader(Span<byte> frame, FrameType type, int payloadLength)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(1 + payloadLength));
        frame[4] = (byte)type;
    }

    public static (uint Length, FrameType Type) ReadHeader(ReadOnlySpan<byte> header) =>
        (BinaryPrimitives.ReadUInt32LittleEndian(header), (FrameType)header[4]);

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

    /// <summary>Where the bytes of a data frame start.</summary>
    public const int DataOffset = HeaderSize;

    /// <summary>The same without a copy: the bytes are already in the buffer, at <see cref="DataOffset"/>.</summary>
    public static ReadOnlyMemory<byte> DataInPlace(FrameType type, byte[] buffer, int count)
    {
        WriteHeader(buffer, type, count);
        return buffer.AsMemory(0, DataOffset + count);
    }

    public static ReadOnlyMemory<byte> Error(string message) =>
        new FrameWriter(FrameType.Error).String(message).ToFrame();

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

    public static string ReadError(ReadOnlySpan<byte> payload)
    {
        FrameReader r = new(payload);
        string message = r.String();
        r.End();
        return message;
    }
}
