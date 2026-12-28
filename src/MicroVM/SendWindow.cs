using System.Buffers;
using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// The Stdin frames of a call: at most <see cref="AgentProtocol.StdinWindow"/> may wait for their StdinTaken, so further
/// writers wait for a place.
/// </summary>
internal sealed class SendWindow(Func<ReadOnlyMemory<byte>, Task> sendFrame)
{
    private readonly SemaphoreSlim _places = new(AgentProtocol.StdinWindow);

    public async Task SendAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        await _places.WaitAsync(ct).ConfigureAwait(false);
        // Not with ct: a chunk that took a place must go out, or the place is lost.
        Task send = SendCopyAsync(chunk);
        try
        {
            await send.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            send.ObserveFault();
            throw;
        }
    }

    /// <summary>Copies the chunk before it returns: after a cancellation the caller may reuse the memory.</summary>
    private async Task SendCopyAsync(ReadOnlyMemory<byte> chunk)
    {
        byte[] frame = ArrayPool<byte>.Shared.Rent(Frames.DataOffset + chunk.Length);
        try
        {
            chunk.Span.CopyTo(frame.AsSpan(Frames.DataOffset));
            await sendFrame(Frames.DataInPlace(FrameType.Stdin, frame, chunk.Length))
                .ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    /// <summary>The agent has written this many chunks (StdinTaken).</summary>
    public void Taken(uint count)
    {
        if (count is 0 or > AgentProtocol.StdinWindow)
            throw new InvalidDataException($"The guest agent reported {count} chunks as taken.");
        _places.Release((int)count);
    }

    /// <summary>The other side has ended: waiting writers go on, and fail because of that. Call it once.</summary>
    public void ReleaseWriters() => _places.Release(int.MaxValue / 2);
}
