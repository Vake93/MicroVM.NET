namespace MicroVM;

/// <summary>
/// A TCP connection to a server in the guest, from <see cref="ILinuxVm.ConnectAsync"/>. Reads and writes may overlap, one
/// of each. If the connection breaks or the VM ends, they throw <see cref="IOException"/>. Read what the server sends
/// also while writing: once 1 MiB is unread, writes wait too.
/// </summary>
public sealed class VmConnection : Stream
{
    private readonly Stream _stream;
    private readonly Func<CancellationToken, Task> _completeWrites;

    /// <summary>For tests of code that takes an <see cref="ILinuxVm"/>: a connection that reads and writes any stream.</summary>
    /// <param name="stream">Belongs to the connection, which disposes it.</param>
    /// <param name="completeWrites">What <see cref="CompleteWritesAsync"/> does. null = nothing.</param>
    public VmConnection(Stream stream, Func<CancellationToken, Task>? completeWrites = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
        _completeWrites = completeWrites ?? (_ => Task.CompletedTask);
    }

    public override bool CanRead => _stream.CanRead;

    public override bool CanWrite => _stream.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Tells the server that nothing more will be written (a TCP half-close). Reading goes on.</summary>
    public Task CompleteWritesAsync(CancellationToken cancellationToken = default) =>
        _completeWrites(cancellationToken);

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    ) => _stream.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => _stream.ReadAsync(buffer, offset, count, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) =>
        _stream.Read(buffer, offset, count);

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    ) => _stream.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => _stream.WriteAsync(buffer, offset, count, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) =>
        _stream.Write(buffer, offset, count);

    public override void Flush() => _stream.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        _stream.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this); // base.DisposeAsync would dispose the stream again
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _stream.Dispose();
        base.Dispose(disposing);
    }
}
