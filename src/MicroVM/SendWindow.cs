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
        await DataFrame.SendCopyAsync(sendFrame, FrameType.Stdin, chunk, ct).ConfigureAwait(false);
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

/// <summary>Sends the app's bytes as a data frame.</summary>
internal static class DataFrame
{
    /// <summary>
    /// <paramref name="ct"/> ends only the wait: the chunk still goes out, because its place in the window is taken.
    /// </summary>
    public static async Task SendCopyAsync(
        Func<ReadOnlyMemory<byte>, Task> sendFrame,
        FrameType type,
        ReadOnlyMemory<byte> chunk,
        CancellationToken ct
    )
    {
        Task send = CopyAndSendAsync(sendFrame, type, chunk);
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
    private static async Task CopyAndSendAsync(
        Func<ReadOnlyMemory<byte>, Task> sendFrame,
        FrameType type,
        ReadOnlyMemory<byte> chunk
    )
    {
        byte[] frame = ArrayPool<byte>.Shared.Rent(Frames.DataOffset + chunk.Length);
        try
        {
            chunk.Span.CopyTo(frame.AsSpan(Frames.DataOffset));
            await sendFrame(Frames.DataInPlace(type, frame, chunk.Length)).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }
}
