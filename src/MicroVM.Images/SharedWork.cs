namespace MicroVM.Images;

/// <summary>
/// Runs one task per key at a time in this process, however many callers want it, so VMs started together convert
/// their image once. A cancelled caller stops waiting; the work is cancelled when nobody waits for it any more.
/// </summary>
internal sealed class SharedWork
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _running = new(StringComparer.Ordinal);

    private sealed class Entry(Func<CancellationToken, Task> work)
    {
        private readonly CancellationTokenSource _abandoned = new();
        private Task? _task;

        public int Waiters { get; set; }

        /// <summary>Call under the gate.</summary>
        public Task Start() => _task ??= Task.Run(() => work(_abandoned.Token));

        public void Abandon()
        {
            _abandoned.Cancel();
            // Nobody awaits it any more: keep a later failure out of TaskScheduler.UnobservedTaskException.
            _ = _task?.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    public async Task RunAsync(string key, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        Entry? entry;
        Task task;
        lock (_gate)
        {
            if (!_running.TryGetValue(key, out entry))
                _running[key] = entry = new Entry(work);
            entry.Waiters++;
            task = entry.Start();
        }
        try
        {
            await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            bool last;
            lock (_gate)
            {
                last = --entry.Waiters == 0;
                if (last)
                    _running.Remove(key);
            }
            if (last)
                entry.Abandon(); // does nothing if the work is done
        }
    }
}
