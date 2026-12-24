namespace MicroVM.Images;

/// <summary>
/// A response body from a registry. A connection that breaks off, or sends nothing for <paramref name="idle"/>, throws
/// <see cref="RegistryUnavailableException"/> naming <paramref name="what"/>.
/// </summary>
internal sealed class RegistryBody(Stream inner, string what, TimeSpan idle, Action<int>? onRead)
    : Stream
{
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        timeout.CancelAfter(idle);
        try
        {
            int read = await inner.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            onRead?.Invoke(read);
            return read;
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RegistryUnavailableException(
                $"The download of the {what} stalled: nothing arrived for {idle.TotalSeconds:F0} s.",
                e
            );
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            throw new RegistryUnavailableException(
                $"The download of the {what} broke off: {e.Message}",
                e
            );
        }
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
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

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
