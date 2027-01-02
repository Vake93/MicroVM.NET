using System.Text.Json;

namespace MicroVM.UnitTests.Images;

public sealed class ImagePipelineTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("microvm-pipeline-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
    }

    /// <summary>A one-layer `docker save` archive.</summary>
    private string WriteArchive(byte[] layer)
    {
        byte[] config = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                architecture = OciPlatform.Current.Architecture,
                os = "linux",
                config = new { Cmd = new[] { "/bin/sh" } },
                rootfs = new { type = "layers", diff_ids = new[] { Digest.Of(layer).ToString() } },
            }
        );
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "l/layer.tar" } } }
        );
        string path = Path.Combine(_dir, "image.tar");
        TarFixture tar = new TarFixture()
            .File("manifest.json", manifest)
            .File("c.json", config)
            .File("l/layer.tar", layer);
        File.WriteAllBytes(path, tar.Bytes());
        return path;
    }

    /// <summary>A stand-in agent binary: the pipeline only hashes it and copies it into the initrd.</summary>
    private string WriteAgent(byte[] bytes)
    {
        string path = Path.Combine(_dir, "init");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public async Task ASecondPrepareSkipsConversion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archive = WriteArchive(
            new TarFixture().Dir("etc/").File("etc/hostname", "x").Bytes()
        );
        BlobStore store = new(
            Path.Combine(_dir, "cache"),
            HostPlatforms.Current.CreateUserDirectory
        );
        ImagePipeline pipeline = new(store, new ImageLimits(), RegistrySession.Shared);
        string init = WriteAgent([1, 2, 3]);

        PreparedImage first = await pipeline.PrepareAsync(archive, true, init, ct);
        Assert.True(first.Converted);
        string disk = Require.NotNull(first.DiskPath);
        DateTime written = File.GetLastWriteTimeUtc(disk);
        Assert.Empty(Directory.GetFiles(store.TempDir)); // the uncompressed layers are gone

        // The converted image is enough: a second start doesn't copy the archive's layers again.
        Directory.Delete(Path.Combine(store.Root, "blobs"), recursive: true);
        Directory.CreateDirectory(Path.Combine(store.Root, "blobs", "sha256"));

        PreparedImage second = await pipeline.PrepareAsync(archive, true, init, ct);
        Assert.False(second.Converted);
        Assert.Equal(disk, second.DiskPath);
        Assert.Equal(first.InitrdPath, second.InitrdPath);
        Assert.Equal(written, File.GetLastWriteTimeUtc(disk));
        Assert.Contains(
            "etc/hostname",
            ErofsReader.Read(await File.ReadAllBytesAsync(disk, ct)).Keys
        );
        Assert.Single(Directory.GetFiles(Path.Combine(store.Root, "blobs", "sha256"))); // the config
    }

    /// <summary>After an upgrade of the library, the old agent is still in the cache.</summary>
    [Fact]
    public async Task ANewAgentIsNotMistakenForTheCachedOne()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archive = WriteArchive(new TarFixture().File("f", "x").Bytes());
        ImagePipeline pipeline = new(
            new BlobStore(Path.Combine(_dir, "cache"), HostPlatforms.Current.CreateUserDirectory),
            new ImageLimits(),
            RegistrySession.Shared
        );
        PreparedImage old = await pipeline.PrepareAsync(archive, true, WriteAgent([1, 2, 3]), ct);
        PreparedImage upgraded = await pipeline.PrepareAsync(
            archive,
            true,
            WriteAgent([1, 2, 4]),
            ct
        );
        Assert.Equal(new byte[] { 1, 2, 3 }, await ReadInitAsync(old));
        Assert.Equal(new byte[] { 1, 2, 4 }, await ReadInitAsync(upgraded));
        Assert.False(upgraded.Converted); // the image's disk doesn't hold the agent

        async Task<byte[]> ReadInitAsync(PreparedImage image) =>
            CpioReader
                .Read(await File.ReadAllBytesAsync(image.InitrdPath, ct))
                .Single(e => e.Name == "init")
                .Data;
    }

    /// <summary>Later starts trust a converted file by its name, so a failure must not leave one.</summary>
    [Fact]
    public async Task AFailedConversionLeavesNothingBehind()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A tar can hold this name, but EROFS can't: the conversion fails once it is writing.
        string archive = WriteArchive(new TarFixture().File(new string('n', 256), "x").Bytes());
        BlobStore store = new(
            Path.Combine(_dir, "cache"),
            HostPlatforms.Current.CreateUserDirectory
        );
        ImagePipeline pipeline = new(store, new ImageLimits(), RegistrySession.Shared);
        string init = WriteAgent([1, 2, 3]);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
                pipeline.PrepareAsync(archive, true, init, ct)
            );
            Assert.Contains("1 to 255 bytes", e.Message, StringComparison.Ordinal);
        }
        Assert.Empty(Directory.GetFiles(Path.Combine(store.Root, "rootfs"), "*.img"));
        Assert.Empty(Directory.GetFiles(store.TempDir));
    }

    [Fact]
    public async Task WorkIsSharedAndOneCallersCancellationDoesNotStopIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SharedWork shared = new();
        TaskCompletionSource release = new();
        int runs = 0;
        async Task Work(Action<ImageProgress> report, CancellationToken workCt)
        {
            Interlocked.Increment(ref runs);
            await release.Task.WaitAsync(workCt);
        }
        using CancellationTokenSource impatient = new();
        Task first = shared.RunAsync("k", Work, onProgress: null, impatient.Token);
        Task second = shared.RunAsync("k", Work, onProgress: null, ct);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        release.SetResult();
        await second;
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task WorkThatFailsWithNobodyWaitingIsNotReported()
    {
        string message = $"late {Guid.NewGuid()}";
        bool reported = await UnobservedFaults.ReportedAsync(message, async () =>
        {
            using CancellationTokenSource caller = new();
            TaskCompletionSource fail = new();
            TestClock clock = new();
            Task only = new SharedWork { Clock = clock }.RunAsync(
                "k",
                async (_, _) =>
                {
                    await fail.Task;
                    throw new IOException(message);
                },
                onProgress: null,
                caller.Token
            );
            await caller.CancelAsync();
            await clock.PassAsync(SharedWork.CleanupTime); // the caller doesn't wait for it forever
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => only);
            fail.SetResult();
        });
        Assert.False(reported);
    }

    [Fact]
    public async Task TheLastCallerWaitsUntilTheWorkHasCleanedUp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        TaskCompletionSource cleaning = new();
        TaskCompletionSource cleaned = new();
        using CancellationTokenSource caller = new();
        Task only = new SharedWork().RunAsync(
            "k",
            async (_, workCt) =>
            {
                try
                {
                    await Until.CancelledAsync(workCt);
                }
                finally
                {
                    cleaning.SetResult();
                    await cleaned.Task;
                }
            },
            onProgress: null,
            caller.Token
        );
        await caller.CancelAsync();
        await cleaning.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(only.IsCompleted);
        cleaned.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => only);
    }

    /// <summary>So the app can delete the cache as soon as its start has ended.</summary>
    [Fact]
    public async Task AConversionThatIsGivenUpLeavesNoTemporaryFiles()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archive = WriteArchive(new TarFixture().File("big", new byte[50_000_000]).Bytes());
        BlobStore store = new(
            Path.Combine(_dir, "cache"),
            HostPlatforms.Current.CreateUserDirectory
        );
        InvalidOperationException failure = new("handler");
        ImagePipeline pipeline = new(
            store,
            new ImageLimits(),
            RegistrySession.Shared,
            onProgress: p =>
            {
                if (p.Percent >= 40) // while it unpacks the layer
                    throw failure;
            }
        );
        string init = WriteAgent([1]);
        Assert.Same(
            failure,
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                pipeline.PrepareAsync(archive, true, init, ct)
            )
        );
        Assert.Empty(Directory.GetFiles(store.TempDir));
        Directory.Delete(store.Root, recursive: true);
    }

    [Fact]
    public async Task WorkNobodyWaitsForIsCancelled()
    {
        SharedWork shared = new();
        TaskCompletionSource cancelled = new();
        using CancellationTokenSource caller = new();
        Task only = shared.RunAsync(
            "k",
            async (_, workCt) =>
            {
                workCt.Register(cancelled.SetResult);
                await Until.CancelledAsync(workCt);
            },
            onProgress: null,
            caller.Token
        );
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => only);
        await cancelled.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
    }

    /// <summary>A VM started while its image is being converted for another one hears how far that is.</summary>
    [Fact]
    public async Task EveryCallerFollowsTheSharedWork()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SharedWork shared = new();
        TaskCompletionSource atHalf = new();
        TaskCompletionSource goOn = new();
        TaskCompletionSource lateHeard = new();
        async Task Work(Action<ImageProgress> report, CancellationToken workCt)
        {
            report(Prepared(10));
            report(Prepared(50));
            atHalf.SetResult();
            await goOn.Task.WaitAsync(workCt);
            report(Prepared(100));
        }
        List<int> early = [];
        List<int> late = [];
        Task first = shared.RunAsync("k", Work, p => early.Add(p.Percent), ct);
        await atHalf.Task.WaitAsync(ct);
        Task second = shared.RunAsync(
            "k",
            Work,
            p =>
            {
                late.Add(p.Percent);
                lateHeard.TrySetResult();
            },
            ct
        );
        await lateHeard.Task.WaitAsync(ct);
        goOn.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal([10, 50, 100], early);
        Assert.Equal([50, 100], late);
    }

    [Fact]
    public async Task AFailingProgressHandlerEndsOnlyItsOwnCall()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SharedWork shared = new();
        TaskCompletionSource goOn = new();
        async Task Work(Action<ImageProgress> report, CancellationToken workCt)
        {
            report(Prepared(10));
            await goOn.Task.WaitAsync(workCt);
        }
        Task other = shared.RunAsync("k", Work, onProgress: null, ct);
        InvalidOperationException failure = new("handler");
        Assert.Same(
            failure,
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                shared.RunAsync("k", Work, _ => throw failure, ct)
            )
        );
        Assert.False(other.IsCompleted);
        goOn.SetResult();
        await other;
    }

    /// <summary>The handler goes through its reports after the work has failed. A new start then tries again.</summary>
    [Fact]
    public async Task ASlowProgressHandlerDoesNotKeepFailedWork()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        SharedWork shared = new();
        TaskCompletionSource inHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource failNow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool ranAgain = false;
        using ManualResetEventSlim handlerMayReturn = new();
        async Task Fail(Action<ImageProgress> report, CancellationToken workCt)
        {
            report(Prepared(10));
            await failNow.Task.WaitAsync(workCt);
            throw new IOException("first");
        }
        // Not on this thread, which the handler would block.
        Task slow = Task.Run(
            () =>
                shared.RunAsync(
                    "k",
                    Fail,
                    _ =>
                    {
                        inHandler.SetResult();
                        handlerMayReturn.Wait(ct);
                    },
                    ct
                ),
            ct
        );
        try
        {
            await inHandler.Task.WaitAsync(ct);
            Task sharing = shared.RunAsync("k", Fail, onProgress: null, ct);
            failNow.SetResult();
            await Assert.ThrowsAsync<IOException>(() => sharing); // so the work has ended
            Assert.False(slow.IsCompleted);
            await shared.RunAsync(
                "k",
                (_, _) =>
                {
                    ranAgain = true;
                    return Task.CompletedTask;
                },
                onProgress: null,
                ct
            );
            Assert.True(ranAgain);
        }
        finally
        {
            handlerMayReturn.Set();
        }
        await Assert.ThrowsAsync<IOException>(() => slow);
    }

    private static ImageProgress Prepared(int percent) =>
        new(IsDownload: false, percent, DownloadedBytes: 0, DownloadBytes: 0);

    [Fact]
    public async Task AConversionReportsItsProgressAndACachedImageNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archive = WriteArchive(new TarFixture().File("big", new byte[5_000_000]).Bytes());
        List<ImageProgress> reports = [];
        ImagePipeline pipeline = new(
            new BlobStore(Path.Combine(_dir, "cache"), HostPlatforms.Current.CreateUserDirectory),
            new ImageLimits(),
            RegistrySession.Shared,
            onProgress: reports.Add
        );
        string init = WriteAgent([1]);
        await pipeline.PrepareAsync(archive, true, init, ct);
        Assert.All(reports, r => Assert.False(r.IsDownload)); // an archive is not a download
        int[] percents = [.. reports.Select(r => r.Percent)];
        Assert.Equal(percents.Order().Distinct(), percents);
        Assert.Equal((0, 100), (percents[0], percents[^1]));
        // Each of its three parts, copying, unpacking and writing, is seen under way.
        Assert.All([0, 33, 66], from => Assert.Contains(percents, p => p > from && p < from + 33));

        reports.Clear();
        await pipeline.PrepareAsync(archive, true, init, ct);
        Assert.Empty(reports);
    }

    [Fact]
    public async Task TheAgentInitrdHoldsOnlyOurArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archive = WriteArchive(new TarFixture().File("big", new byte[100_000]).Bytes());
        ImagePipeline pipeline = new(
            new BlobStore(Path.Combine(_dir, "cache"), HostPlatforms.Current.CreateUserDirectory),
            new ImageLimits(),
            RegistrySession.Shared
        );
        PreparedImage prepared = await pipeline.PrepareAsync(archive, true, WriteAgent([7, 7]), ct);
        List<CpioReader.Entry> entries = CpioReader.Read(
            await File.ReadAllBytesAsync(prepared.InitrdPath, ct)
        );
        Assert.Contains(entries, e => e.Name == "init");
        Assert.Contains(entries, e => e.Name == "rootfs");
        Assert.DoesNotContain(entries, e => e.Name.StartsWith("rootfs/", StringComparison.Ordinal));
    }
}
