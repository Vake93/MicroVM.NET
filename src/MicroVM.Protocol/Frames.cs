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
/// little-endian; strings (UTF-8) and byte arrays carry a u32 length.
/// </summary>
internal sealed class FrameWriter
{
    const int HeaderSize = 5;
    byte[] _buffer;
    int _length = HeaderSize;

    public FrameWriter(FrameType type, int capacity = 128)
    {
        _buffer = new byte[HeaderSize + capacity];
        _buffer[4] = (byte)type;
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

    public FrameWriter Bytes(ReadOnlySpan<byte> value)
    {
        U32((uint)value.Length);
        value.CopyTo(Take(value.Length));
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
        if (_length - HeaderSize > AgentProtocol.MaxPayload)
            throw new InvalidOperationException(
                $"A frame can carry at most {AgentProtocol.MaxPayload} bytes."
            );
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer, (uint)(_length - 4));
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

    public byte[] Bytes() => Take(Length()).ToArray();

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
    readonly byte[] _header = new byte[5];

    /// <summary>
    /// Sends one frame. <paramref name="ct"/> cancels only the wait: the frame still goes out whole, because after half
    /// a frame the other side would misread every later one. So don't reuse the memory after a cancellation.
    /// </summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await WriteWholeAsync(frame).WaitAsync(ct).ConfigureAwait(false);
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
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(_header);
        if (length is 0 or > AgentProtocol.MaxPayload + 1)
            throw new InvalidDataException(
                $"Bad frame length {length}: the other side doesn't speak this protocol."
            );
        byte[] payload = new byte[length - 1];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return new Frame((FrameType)_header[4], payload);
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
