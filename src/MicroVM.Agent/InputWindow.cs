using System.Threading.Channels;

namespace MicroVM.Agent;

/// <summary>
/// A call's Stdin frames, on their way to a process or a server. The connection's reader adds them and never waits;
/// <see cref="AgentProtocol.StdinWindow"/> bounds how many there can be.
/// </summary>
internal sealed class InputWindow
{
    private readonly Channel<byte[]?> _chunks = Channel.CreateUnbounded<byte[]?>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
    );
    private int _pending;
    private int _unreported;

    public void Add(byte[] chunk)
    {
        if (Interlocked.Increment(ref _pending) > AgentProtocol.StdinWindow)
            throw new InvalidDataException("The host sent more stdin than the window allows.");
        _chunks.Writer.TryWrite(chunk);
    }

    /// <summary>The host's CloseStdin.</summary>
    public void AddEnd() => _chunks.Writer.TryWrite(null);

    /// <summary>Nothing more will come: the host is gone.</summary>
    public void Complete() => _chunks.Writer.TryComplete();

    /// <summary>
    /// The chunks, and null for <see cref="AddEnd"/>. Call <see cref="Taken"/> after each chunk.
    /// </summary>
    public IAsyncEnumerable<byte[]?> ReadAllAsync() => _chunks.Reader.ReadAllAsync();

    /// <summary>
    /// A chunk is written or discarded. Returns how many of them to report to the host now: 0, or half a window at once,
    /// as a message for each would cost as much as a short answer.
    /// </summary>
    public uint Taken()
    {
        if (++_unreported < AgentProtocol.StdinWindow / 2)
            return 0;
        int count = _unreported;
        _unreported = 0;
        Interlocked.Add(ref _pending, -count);
        return (uint)count;
    }
}
