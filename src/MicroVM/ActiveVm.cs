namespace MicroVM;

/// <summary>
/// One VM's share of the active VM metrics. It counts from <see cref="Begin"/> to the first <see cref="End"/>; an End
/// before Begin (a VM that didn't start) and later ones do nothing.
/// </summary>
internal sealed class ActiveVm(long memoryBytes)
{
    private const int NotStarted = 0;
    private const int Active = 1;
    private const int Ended = 2;
    private int _state = NotStarted;

    public void Begin()
    {
        VmMetrics.VmBecameActive(memoryBytes);
        Volatile.Write(ref _state, Active);
    }

    public void End(bool requested)
    {
        if (Interlocked.CompareExchange(ref _state, Ended, Active) == Active)
            VmMetrics.ActiveVmEnded(memoryBytes, requested);
    }
}
