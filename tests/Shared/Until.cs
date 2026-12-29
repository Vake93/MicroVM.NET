namespace MicroVM.Tests;

internal static class Until
{
    /// <summary>
    /// Never completes; throws once <paramref name="ct"/> is cancelled. Not on the thread that cancels: the caller's
    /// code would then run inside the cancellation.
    /// </summary>
    public static async Task CancelledAsync(CancellationToken ct)
    {
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CancellationTokenRegistration r = ct.Register(() =>
            cancelled.TrySetCanceled(ct)
        );
        await cancelled.Task;
    }
}
