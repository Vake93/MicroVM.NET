namespace MicroVM.VmTests;

/// <summary>
/// Measures how far this process's managed heap grows, from construction until <see cref="StopAsync"/>. Counts live
/// objects only: each sample forces a collection, because garbage isn't buffering.
/// </summary>
internal sealed class HeapSampler : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly long _before = LiveBytes();
    private readonly Task<long> _peak;

    public HeapSampler() => _peak = Task.Run(SampleUntilStoppedAsync);

    /// <summary>Stops sampling and returns the largest growth seen, in bytes.</summary>
    public async Task<long> StopAsync()
    {
        await _stop.CancelAsync();
        return await _peak - _before;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
    }

    private async Task<long> SampleUntilStoppedAsync()
    {
        long peak = _before;
        while (!_stop.IsCancellationRequested)
        {
            peak = Math.Max(peak, LiveBytes());
            await Task.Delay(50, _stop.Token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        return peak;
    }

    private static long LiveBytes() => GC.GetTotalMemory(forceFullCollection: true);
}
