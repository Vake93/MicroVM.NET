namespace MicroVM.UnitTests;

/// <summary>Finds tasks that failed with nobody awaiting them, which apps see in their log or crash reporter.</summary>
internal static class UnobservedFaults
{
    /// <summary>
    /// Runs <paramref name="leaveTask"/>, which leaves a task behind that has failed with <paramref name="message"/>, and
    /// returns whether that was reported as unobserved.
    /// </summary>
    public static async Task<bool> ReportedAsync(string message, Func<Task> leaveTask)
    {
        bool reported = false;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            // Other tests run at the same time.
            if (e.Exception.InnerExceptions.Any(i => i.Message == message))
                Volatile.Write(ref reported, true);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await leaveTask();
            for (int i = 0; i < 10 && !Volatile.Read(ref reported); i++)
            {
                await Task.Yield(); // so that nothing on this stack still holds the task
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return Volatile.Read(ref reported);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }
}
