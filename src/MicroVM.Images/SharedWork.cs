using System.Threading.Channels;

namespace MicroVM.Images;

/// <summary>
/// Runs one task per key at a time in this process, however many callers want it, so VMs started together convert
/// their image once. A cancelled caller stops waiting; the work is cancelled when nobody waits for it any more, and the
/// last caller waits for it to clean up.
/// </summary>
internal sealed class SharedWork
{
    /// <summary>For cancelled work to end. It may be writing to a slow disk, which can't be cancelled.</summary>
    internal static readonly TimeSpan CleanupTime = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _running = new(StringComparer.Ordinal);

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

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
        Channel<ImageProgress>? reports;
        lock (_gate)
        {
            if (!_running.TryGetValue(key, out entry))
                _running[key] = entry = new Entry(work);
            entry.Waiters++;
            reports = onProgress is null ? null : entry.Listen();
            // Work that has ended is not joined, even while a slow handler still goes through its reports.
            task = entry.Start(ended => Remove(key, ended));
        }
        try
        {
            if (onProgress is not null && reports is not null)
                await foreach (
                    ImageProgress progress in reports.Reader.ReadAllAsync(ct).ConfigureAwait(false)
                )
                    onProgress(progress);
            await task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (reports is not null)
                entry.StopListening(reports);
            bool last;
            lock (_gate)
            {
                last = --entry.Waiters == 0;
                if (last)
                    Remove(key, entry);
            }
            if (last)
                await entry.AbandonAsync(Clock).ConfigureAwait(false); // does nothing if the work is done
        }
    }

    /// <summary>Later callers start anew. The key may already be another entry's.</summary>
    private void Remove(string key, Entry entry)
    {
        lock (_gate)
            if (_running.TryGetValue(key, out Entry? current) && current == entry)
                _running.Remove(key);
    }

    private sealed class Entry(Func<Action<ImageProgress>, CancellationToken, Task> work)
    {
        private readonly CancellationTokenSource _abandoned = new();
        private readonly Lock _reportGate = new();
        private readonly List<Channel<ImageProgress>> _listeners = [];
        private ImageProgress? _last;
        private Task? _task;

        public int Waiters { get; set; }

        /// <summary>Call under the gate. <paramref name="onEnd"/> runs before the task ends.</summary>
        public Task Start(Action<Entry> onEnd) => _task ??= Task.Run(() => RunAsync(onEnd));

        /// <summary>
        /// The latest report, if there is one, and those that follow, until the work ends. Call under the gate, before
        /// <see cref="Start"/>, to miss nothing.
        /// </summary>
        public Channel<ImageProgress> Listen()
        {
            Channel<ImageProgress> reports = Channel.CreateUnbounded<ImageProgress>();
            lock (_reportGate)
            {
                if (_last is { } last)
                    reports.Writer.TryWrite(last);
                _listeners.Add(reports);
            }
            return reports;
        }

        public void StopListening(Channel<ImageProgress> reports)
        {
            lock (_reportGate)
                _listeners.Remove(reports);
        }

        /// <summary>Cancels the work and waits until it has ended, so that its temporary files are gone. Never throws.</summary>
        public async Task AbandonAsync(TimeProvider clock)
        {
            await _abandoned.CancelAsync().ConfigureAwait(false);
            if (_task is null)
                return;
            // Nobody awaits it after this: keep a later failure out of TaskScheduler.UnobservedTaskException.
            _ = _task.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            await _task
                .WaitAsync(CleanupTime, clock)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private async Task RunAsync(Action<Entry> onEnd)
        {
            try
            {
                await work(Report, _abandoned.Token).ConfigureAwait(false);
            }
            finally
            {
                onEnd(this);
                lock (_reportGate)
                    foreach (Channel<ImageProgress> listener in _listeners)
                        listener.Writer.Complete();
            }
        }

        private void Report(ImageProgress progress)
        {
            lock (_reportGate)
            {
                _last = progress;
                foreach (Channel<ImageProgress> listener in _listeners)
                    listener.Writer.TryWrite(progress);
            }
        }
    }
}
