namespace MicroVM.VmTests;

/// <summary>Waiting for what other processes do to files, by the OS's notices of changes.</summary>
internal static class FolderWatch
{
    /// <summary>Looks at each change to <paramref name="folder"/>, and once more at the limit.</summary>
    /// <param name="filter">The names of the entries whose changes matter.</param>
    /// <returns>Whether <paramref name="condition"/> held in time.</returns>
    public static async Task<bool> UntilAsync(
        string folder,
        Func<bool> condition,
        TimeSpan limit,
        CancellationToken ct,
        string filter = "*"
    )
    {
        SemaphoreSlim changed = new(0); // not disposed: a last notice may still come
        using FileSystemWatcher watcher = new(folder, filter);
        watcher.Created += (_, _) => changed.Release();
        watcher.Changed += (_, _) => changed.Release();
        watcher.Deleted += (_, _) => changed.Release();
        watcher.Renamed += (_, _) => changed.Release();
        watcher.EnableRaisingEvents = true;

        Stopwatch waited = Stopwatch.StartNew();
        while (!condition())
        {
            TimeSpan left = limit - waited.Elapsed;
            if (left <= TimeSpan.Zero || !await changed.WaitAsync(left, ct))
                return condition();
        }
        return true;
    }
}
