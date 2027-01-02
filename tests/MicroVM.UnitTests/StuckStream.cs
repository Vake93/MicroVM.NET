namespace MicroVM.UnitTests;

/// <summary>
/// The connection to a guest that has halted: it stays open, but nothing more comes, and a write never ends by itself.
/// </summary>
/// <param name="received">What came before that.</param>
/// <param name="freeWrites">How many writes still work.</param>
internal sealed class StuckStream(ReadOnlyMemory<byte> received, int freeWrites) : Stream
{
    private readonly TaskCompletionSource _stuck = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _closed = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private ReadOnlyMemory<byte> _unread = received;
    private int _freeWrites = freeWrites;

    /// <summary>Ends when a write has begun that doesn't work.</summary>
    public Task Stuck => _stuck.Task;

    public int Disposals { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_unread.IsEmpty)
            await Until.CancelledAsync(ct);
        int n = Math.Min(buffer.Length, _unread.Length);
        _unread[..n].CopyTo(buffer);
        _unread = _unread[n..];
        return n;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        if (_freeWrites-- > 0)
            return;
        _stuck.TrySetResult();
        await _closed.Task;
        throw new IOException("The connection was closed here.");
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        Disposals++;
        _closed.TrySetResult();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
