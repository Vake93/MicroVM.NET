using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// Waits for the one connection that the agent makes to the host. Owns it until <see cref="TakeAsync"/> has handed it over,
/// so one that arrives while the start fails is closed too.
/// </summary>
internal sealed class AgentListener : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task<Stream> _accept;
    private bool _taken;

    /// <summary>Listens from now on. Create it before the guest runs: the agent gives up if nobody listens.</summary>
    public AgentListener(IVmInstance vm) =>
        _accept = vm.AcceptVsockAsync(AgentProtocol.HostVsockPort, _stop.Token);

    /// <summary>The connection, which the caller then owns. <paramref name="ct"/> ends only the wait.</summary>
    public async Task<Stream> TakeAsync(CancellationToken ct)
    {
        Stream connection = await _accept.WaitAsync(ct).ConfigureAwait(false);
        _taken = true;
        return connection;
    }

    /// <summary>Stops listening. Never throws, as it would hide why the start failed.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            Stream connection = await _accept.ConfigureAwait(false);
            if (!_taken)
                await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception) { } // mostly the cancellation
        _stop.Dispose();
    }
}
