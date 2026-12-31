namespace MicroVM;

/// <summary>
/// The steps of a start, in order. One that has nothing to do is left out: an image that was used before needs no
/// download and no new disk.
/// </summary>
public enum VmStartStage
{
    /// <summary>Checking the host, and finding out what the image consists of.</summary>
    ResolvingImage,

    /// <summary>Downloading the layers that aren't cached. Those that are in are unpacked meanwhile.</summary>
    DownloadingImage,

    /// <summary>Unpacking the layers and making a disk of them, which later starts use again.</summary>
    PreparingDisk,

    /// <summary>From creating the VM until its kernel, network and shares are up.</summary>
    Booting,

    /// <summary>Left out when there is none.</summary>
    StartingMainProcess,

    /// <summary>The last report: the VM is up and its main process has started. It may not be ready for requests yet.</summary>
    Running,
}

/// <summary>How far a start is. For a <see cref="VmStartProgressHandler"/>.</summary>
public sealed record VmStartProgress
{
    internal VmStartProgress() { }

    public VmStartStage Stage { get; internal init; }

    /// <summary>
    /// From 0 to 100, of this stage and not of the whole start. Only for <see cref="VmStartStage.DownloadingImage"/> and
    /// <see cref="VmStartStage.PreparingDisk"/>; null for the others, which can't be measured.
    /// </summary>
    public int? Percent { get; internal init; }

    /// <summary>What has arrived of <see cref="DownloadBytes"/>. null except while downloading.</summary>
    public long? DownloadedBytes { get; internal init; }

    /// <summary>The size of the layers to download, without those in the cache. null except while downloading.</summary>
    public long? DownloadBytes { get; internal init; }
}

/// <summary>
/// Gets a report when a start enters a stage, and for each whole percent of one that can be measured. Stages and
/// percentages only go up. The calls come one at a time and in order, on any thread, and none after the start has ended.
/// The start waits for each call, so return quickly, and don't use an <c>async</c> lambda: nothing would wait for it. An
/// exception ends the start and is what it throws. An <see cref="IProgress{T}"/> can be passed as
/// <c>progress.Report</c>. Create a <see cref="Progress{T}"/> on the UI thread: created elsewhere, it passes reports on
/// through the thread pool, in any order and even after the start.
/// </summary>
public delegate void VmStartProgressHandler(VmStartProgress progress);
