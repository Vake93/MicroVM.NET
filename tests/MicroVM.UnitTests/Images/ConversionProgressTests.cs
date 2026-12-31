namespace MicroVM.UnitTests.Images;

public class ConversionProgressTests
{
    private static readonly Digest A = Digest.Of([1]);
    private static readonly Digest B = Digest.Of([2]);

    private readonly List<ImageProgress> _reports = [];
    private readonly ConversionProgress _progress;

    public ConversionProgressTests() => _progress = new ConversionProgress(_reports.Add);

    private static ImageProgress Download(int percent, long bytes, long total) =>
        new(IsDownload: true, percent, bytes, total);

    [Fact]
    public void ItIsADownloadUntilTheLastLayerIsIn()
    {
        _progress.ExpectDownload(A, 300);
        _progress.ExpectDownload(B, 100);
        _progress.ExpectDownload(B, 100); // an image can have a layer twice, and it is downloaded once
        _progress.Unpacking.Expect(500);
        _progress.Begin();
        _progress.Downloaded(A, 150);
        _progress.DownloadFinished(A);
        _progress.Unpacking.Add(300);
        _progress.DownloadFinished(B);
        _progress.DownloadFinished(B);
        Assert.Equal(
            [
                Download(0, 0, 400),
                Download(37, 150, 400),
                Download(75, 300, 400),
                new ImageProgress(IsDownload: false, 30, 400, 400), // 300 of 500 bytes are half of 60%
            ],
            _reports
        );
    }

    [Fact]
    public void ASecondTryAddsNothingUntilItIsPastTheFirst()
    {
        _progress.ExpectDownload(A, 100);
        _progress.Begin();
        _progress.Downloaded(A, 50);
        _progress.Downloaded(A, 10);
        _progress.Downloaded(A, 50);
        _progress.Downloaded(A, 60);
        Assert.Equal([0, 50, 60], _reports.Select(r => r.Percent));
    }

    [Fact]
    public void AHundredPercentMeansThatTheDiskIsComplete()
    {
        _progress.Unpacking.Expect(10);
        _progress.Begin();
        _progress.Unpacking.Add(10);
        _progress.Unpacking.Finish();
        _progress.Writing.Expect(10);
        _progress.Writing.Add(10);
        Assert.Equal([0, 50, 99], _reports.Select(r => r.Percent));
        _progress.Finish();
        Assert.Equal(100, _reports[^1].Percent);
    }

    [Fact]
    public void EachPercentIsReportedOnce()
    {
        _progress.ExpectDownload(A, 1_000_000);
        for (int i = 0; i <= 1_000_000; i += 100)
            _progress.Downloaded(A, i);
        Assert.Equal(Enumerable.Range(0, 101), _reports.Select(r => r.Percent));
    }

    /// <summary>Layers without content, and an image without files.</summary>
    [Fact]
    public void NothingToDoIsNotADivisionByZero()
    {
        _progress.ExpectDownload(A, 0);
        _progress.Begin();
        _progress.DownloadFinished(A);
        _progress.Unpacking.Expect(0);
        _progress.Writing.Expect(0);
        _progress.Finish();
        Assert.Equal([0, 0, 100], _reports.Select(r => r.Percent));
    }
}
