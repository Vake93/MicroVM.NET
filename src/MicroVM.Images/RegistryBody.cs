namespace MicroVM.Images;

/// <summary>
/// A response body from a registry. A connection that breaks off, or sends nothing for
/// <see cref="RegistrySession.IdleTimeout"/>, throws <see cref="RegistryUnavailableException"/> naming
/// <paramref name="what"/>.
/// </summary>
internal sealed class RegistryBody(
    Stream inner,
    string what,
    RegistrySession session,
    Action<int>? onRead
) : ForwardStream(inner)
{
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        using CancellationTokenSource idle = session.StartIdleTimer();
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            idle.Token
        );
        try
        {
            int read = await Inner.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            onRead?.Invoke(read);
            return read;
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RegistryUnavailableException(
                $"The download of the {what} stalled: nothing arrived for {RegistrySession.IdleTimeout.TotalSeconds:F0} s.",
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
}
