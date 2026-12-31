using System.Runtime.ExceptionServices;

namespace MicroVM;

/// <summary>
/// Tells the caller's handler how one VM start is going. Stages never go back, nor do percentages within one, so a start
/// that falls back to an older image after a broken download stays quiet until it is further than before.
/// </summary>
internal sealed class StartProgress(VmStartProgressHandler? handler)
{
    private VmStartProgress? _last;

    /// <summary>What the handler threw, which ends the start. Kept because the way out can wrap it.</summary>
    public ExceptionDispatchInfo? HandlerFailure { get; private set; }

    /// <summary>For the image pipeline. null when nobody listens.</summary>
    public Action<ImageProgress>? OnImage => handler is null ? null : ReportImage;

    public void Enter(VmStartStage stage) => Report(new VmStartProgress { Stage = stage });

    private void ReportImage(ImageProgress progress) =>
        Report(
            progress.IsDownload
                ? new VmStartProgress
                {
                    Stage = VmStartStage.DownloadingImage,
                    Percent = progress.Percent,
                    DownloadedBytes = progress.DownloadedBytes,
                    DownloadBytes = progress.DownloadBytes,
                }
                : new VmStartProgress
                {
                    Stage = VmStartStage.PreparingDisk,
                    Percent = progress.Percent,
                }
        );

    private void Report(VmStartProgress next)
    {
        if (handler is null || HandlerFailure is not null)
            return;
        if (
            _last is { } last
            && (
                next.Stage < last.Stage
                || (next.Stage == last.Stage && !(next.Percent > last.Percent))
            )
        )
            return;
        _last = next;
        try
        {
            handler(next);
        }
        catch (Exception e)
        {
            HandlerFailure = ExceptionDispatchInfo.Capture(e);
            throw;
        }
    }
}
