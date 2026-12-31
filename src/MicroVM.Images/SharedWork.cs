using System.Threading.Channels;

namespace MicroVM.Images;

/// <summary>
/// Runs one task per key at a time in this process, however many callers want it, so VMs started together convert
/// their image once. A cancelled caller stops waiting; the work is cancelled when nobody waits for it any more.
/// </summary>
internal sealed class SharedWork
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _running = new(StringComparer.Ordinal);

    private sealed class Entry(Func<Action<ImageProgress>, CancellationToken, Task> work)
    {
        private readonly CancellationTokenSource _abandoned = new();
        private readonly Lock _reportGate = new();
        private readonly List<ChannelWriter<ImageProgress>> _listeners = [];
        private ImageProgress? _last;
        private bool _ended;
        private Task? _task;

        public int Waiters { get; set; }

        /// <summary>Call under the gate.</summary>
        public Task Start() => _task ??= Task.Run(RunAsync);

        private async Task RunAsync()
        {
            try
            {
                await work(Report, _abandoned.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_reportGate)
                {
                    _ended = true;
                    foreach (ChannelWriter<ImageProgress> listener in _listeners)
                        listener.Complete();
                }
            }
        }

        private void Report(ImageProgress progress)
        {
            lock (_reportGate)
            {
                _last = progress;
                foreach (ChannelWriter<ImageProgress> listener in _listeners)
                    listener.TryWrite(progress);
            }
        }

        /// <summary>The latest report, if there is one, and those that follow, until the work ends.</summary>
        public ChannelReader<ImageProgress> Listen()
        {
            Channel<ImageProgress> reports = Channel.CreateUnbounded<ImageProgress>();
            lock (_reportGate)
            {
                if (_last is { } last)
                    reports.Writer.TryWrite(last);
                if (_ended)
                    reports.Writer.Complete();
                else
                    _listeners.Add(reports.Writer);
            }
            return reports.Reader;
        }

        public void Abandon()
        {
            _abandoned.Cancel();
            // Nobody awaits it any more: keep a later failure out of TaskScheduler.UnobservedTaskException.
            _ = _task?.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    /// <param name="work">Gets a function for its progress reports.</param>
    /// <param name="onProgress">
    /// Called one report at a time, only until this returns. A slow or failing one affects this caller, not the work or
    /// the other callers.
    /// </param>
    public async Task RunAsync(
        string key,
        Func<Action<ImageProgress>, CancellationToken, Task> work,
        Action<ImageProgress>? onProgress,
        CancellationToken ct
    )
    {
        Entry? entry;
        Task task;
        ChannelReader<ImageProgress>? reports;
        lock (_gate)
        {
            if (!_running.TryGetValue(key, out entry))
                _running[key] = entry = new Entry(work);
            entry.Waiters++;
            reports = onProgress is null ? null : entry.Listen(); // before the start, to miss nothing
            task = entry.Start();
        }
        try
        {
            if (onProgress is not null && reports is not null)
                await foreach (
                    ImageProgress progress in reports.ReadAllAsync(ct).ConfigureAwait(false)
                )
                    onProgress(progress);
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
