namespace MicroVM.VmTests;

/// <summary>
/// Measures how far this process's managed heap grows, from construction until <see cref="StopAsync"/>. Counts live
/// objects only: each sample forces a collection, because garbage isn't buffering.
/// </summary>
internal sealed class HeapSampler : IAsyncDisposable
{
    private readonly PeriodicTimer _samples = new(TimeSpan.FromMilliseconds(50));
    private readonly long _before = LiveBytes();
    private readonly Task<long> _peak;

    public HeapSampler() => _peak = Task.Run(SampleUntilStoppedAsync);

    /// <summary>Stops sampling and returns the largest growth seen, in bytes.</summary>
    public async Task<long> StopAsync()
    {
        _samples.Dispose(); // ends the wait for the next one
        return await _peak - _before;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task<long> SampleUntilStoppedAsync()
    {
        long peak = _before;
        do peak = Math.Max(peak, LiveBytes());
        while (await _samples.WaitForNextTickAsync());
        return peak;
    }

    private static long LiveBytes() => GC.GetTotalMemory(forceFullCollection: true);
}
