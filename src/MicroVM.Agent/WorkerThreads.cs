namespace MicroVM.Agent;

/// <summary>
/// Creates every pool thread the agent will use, before the guest runs anything. .NET creates them when work arrives,
/// and a failure there is unhandled: once the guest is out of threads, that would end PID 1, and with it the VM.
/// The project file keeps idle ones from exiting (ThreadTimeoutMs).
/// </summary>
internal static class WorkerThreads
{
    /// <summary>A few more than one, for calls that block a thread for a moment, such as starting a process.</summary>
    private const int Minimum = 4;

    public static void Reserve()
    {
        int count = Math.Max(Minimum, Environment.ProcessorCount);
        if (!ThreadPool.SetMinThreads(count, count) || !ThreadPool.SetMaxThreads(count, count))
            throw new InvalidOperationException($"Could not set the pool to {count} threads.");
        // Each waits for the others, so no thread can take two. Not disposed: they may still be leaving Wait.
        CountdownEvent running = new(count);
        for (int i = 0; i < count; i++)
            ThreadPool.UnsafeQueueUserWorkItem(
                static running =>
                {
                    running.Signal();
                    running.Wait();
                },
                running,
                preferLocal: false
            );
        running.Wait();
    }
}
