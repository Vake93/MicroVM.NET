namespace MicroVM.Agent;

internal static class TaskExtensions
{
    /// <summary>
    /// For a task that may be left running with nobody awaiting it: if it fails later, that doesn't reach the app's
    /// <see cref="TaskScheduler.UnobservedTaskException"/>.
    /// </summary>
    public static void ObserveFault(this Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
}
