using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// The connections to the agent that no call uses now. A call that ended as it should leaves its connection for the next
/// one, as opening one takes about as long as the rest of a short call.
/// </summary>
internal sealed class AgentConnections
{
    /// <summary>More calls than this at once open connections of their own, and close them.</summary>
    private const int MaxIdle = 8;

    private readonly Stack<FrameStream> _idle = [];
    private bool _closed; // guarded by _idle

    public FrameStream? Take()
    {
        lock (_idle)
            return _idle.TryPop(out FrameStream? frames) ? frames : null;
    }

    /// <summary>
    /// Takes over the connection of a call that has read its last frame and sends nothing more. Late writes of that call
    /// fail with <see cref="ObjectDisposedException"/>.
    /// </summary>
    public async ValueTask ReturnAsync(FrameStream frames)
    {
        if (await frames.NextAsync().ConfigureAwait(false) is { } next)
        {
            lock (_idle)
            {
                if (!_closed && _idle.Count < MaxIdle)
                {
                    _idle.Push(next);
                    return;
                }
            }
            await next.DisposeAsync().ConfigureAwait(false);
        }
        await frames.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// From now on every call closes its connection. By that the agent sees that the host has a call's last output, which
    /// it waits for before it powers off.
    /// </summary>
    public async ValueTask CloseAsync()
    {
        FrameStream[] idle;
        lock (_idle)
        {
            _closed = true;
            idle = [.. _idle];
            _idle.Clear();
        }
        foreach (FrameStream frames in idle)
            await frames.DisposeAsync().ConfigureAwait(false);
    }
}
