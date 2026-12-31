namespace MicroVM.UnitTests;

public class StartProgressTests
{
    private readonly List<VmStartProgress> _reports = [];

    private static ImageProgress Download(int percent) =>
        new(IsDownload: true, percent, percent, DownloadBytes: 100);

    private static ImageProgress Prepare(int percent) =>
        new(IsDownload: false, percent, DownloadedBytes: 100, DownloadBytes: 100);

    [Fact]
    public void OnlyMeasuredStagesHaveNumbers()
    {
        StartProgress progress = new(_reports.Add);
        Action<ImageProgress> onImage = Require.NotNull(progress.OnImage);
        progress.Enter(VmStartStage.ResolvingImage);
        onImage(Download(40));
        onImage(Prepare(5));
        progress.Enter(VmStartStage.Running);
        Assert.Equal(
            [
                (VmStartStage.ResolvingImage, null, null, null),
                (VmStartStage.DownloadingImage, 40, 40L, 100L),
                (VmStartStage.PreparingDisk, 5, null, null),
                (VmStartStage.Running, (int?)null, (long?)null, (long?)null),
            ],
            _reports.Select(r => (r.Stage, r.Percent, r.DownloadedBytes, r.DownloadBytes))
        );
    }

    /// <summary>After a broken download, a start can fall back to an older image, which may need work of its own.</summary>
    [Fact]
    public void ItNeverGoesBack()
    {
        StartProgress progress = new(_reports.Add);
        Action<ImageProgress> onImage = Require.NotNull(progress.OnImage);
        onImage(Download(60));
        onImage(Download(0));
        onImage(Download(60));
        onImage(Prepare(10));
        onImage(Download(90));
        progress.Enter(VmStartStage.Booting);
        progress.Enter(VmStartStage.Booting);
        Assert.Equal(
            [VmStartStage.DownloadingImage, VmStartStage.PreparingDisk, VmStartStage.Booting],
            _reports.Select(r => r.Stage)
        );
    }

    [Fact]
    public void AFailingHandlerIsNotCalledAgain()
    {
        int calls = 0;
        IOException failure = new("The pipe is closed.");
        StartProgress progress = new(_ =>
        {
            calls++;
            throw failure;
        });
        Assert.Same(
            failure,
            Assert.Throws<IOException>(() => progress.Enter(VmStartStage.ResolvingImage))
        );
        progress.Enter(VmStartStage.Booting);
        Assert.Equal(1, calls);
        Assert.Same(failure, Require.NotNull(progress.HandlerFailure).SourceException);
    }

    [Fact]
    public void WithoutAHandlerThePipelineHasNobodyToTell() =>
        Assert.Null(new StartProgress(null).OnImage);

    /// <summary>All ways to call it compile, and options that are refused at once give no report.</summary>
    [Fact]
    public async Task AStartNeedsNeitherAHandlerNorAToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        LinuxVmOptions refused = new() { Image = "alpine", Cpus = 0 };
        IProgress<VmStartProgress> standard = new Progress<VmStartProgress>(_reports.Add);
#pragma warning disable xUnit1051 // calls without a token are part of the test
        Func<Task<LinuxVm>>[] starts =
        [
            () => LinuxVm.StartAsync(refused),
            () => LinuxVm.StartAsync(refused, ct),
            () => LinuxVm.StartAsync(refused, cancellationToken: ct),
            () => LinuxVm.StartAsync(refused, default),
            () => LinuxVm.StartAsync(refused, p => _reports.Add(p)),
            () => LinuxVm.StartAsync(refused, _reports.Add, ct),
            () => LinuxVm.StartAsync(refused, onProgress: null, ct),
            () => LinuxVm.StartAsync(refused, standard.Report, ct),
        ];
#pragma warning restore xUnit1051
        foreach (Func<Task<LinuxVm>> start in starts)
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(start);
        Assert.Empty(_reports);
    }
}
