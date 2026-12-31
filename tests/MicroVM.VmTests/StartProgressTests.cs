using System.Formats.Tar;

namespace MicroVM.VmTests;

/// <summary>What a start's progress handler hears.</summary>
[Trait("Category", "Vm")]
public class StartProgressTests
{
    private static readonly LinuxVmOptions Alpine = new()
    {
        Image = "alpine",
        Command = ["sleep", "1000"],
        MemoryMb = 256,
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACachedImageGoesStraightToBooting(bool withMainProcess)
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(2));
        await using (await LinuxVm.StartAsync(Alpine, ct)) { } // in the cache from here on

        List<VmStartProgress> reports = [];
        LinuxVmOptions options = withMainProcess
            ? Alpine
            : Alpine with
            {
                Command = null,
                StartMainProcess = false,
            };
        await using LinuxVm vm = await LinuxVm.StartAsync(options, reports.Add, ct);
        VmStartStage[] expected =
        [
            VmStartStage.ResolvingImage,
            VmStartStage.Booting,
            .. withMainProcess ? [VmStartStage.StartingMainProcess] : Array.Empty<VmStartStage>(),
            VmStartStage.Running,
        ];
        Assert.Equal(expected, reports.Select(r => r.Stage));
        Assert.All(reports, r => Assert.Null(r.Percent));
    }

    /// <summary>Two starts share the conversion, and both hear about it.</summary>
    [Fact]
    public async Task ANewImageReportsHowFarItsDiskIs()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        using TestArchive archive = await NewImageAsync(ct);
        LinuxVmOptions options = Alpine with { Image = ImageRef.FromArchive(archive.FilePath) };
        List<VmStartProgress>[] reports =
        [
            [],
            [],
        ];
        LinuxVm[] vms = await Task.WhenAll(
            reports.Select(r => LinuxVm.StartAsync(options, r.Add, ct))
        );
        foreach (LinuxVm vm in vms)
            await vm.DisposeAsync();

        Assert.All(reports, r =>
        {
            Assert.Equal(
                [
                    VmStartStage.ResolvingImage,
                    VmStartStage.PreparingDisk,
                    VmStartStage.Booting,
                    VmStartStage.StartingMainProcess,
                    VmStartStage.Running,
                ],
                r.Select(p => p.Stage).Distinct()
            );
            int[] percents = [.. r.Select(p => p.Percent).OfType<int>()];
            Assert.Equal(percents.Order().Distinct(), percents);
            Assert.True(percents.Length > 10, string.Join(' ', percents));
            Assert.Equal(100, percents[^1]);
        });
    }

    /// <summary>Its own exception comes out, also where the library wraps an IOException, and nothing keeps running.</summary>
    [Theory]
    [InlineData(VmStartStage.ResolvingImage)]
    [InlineData(VmStartStage.PreparingDisk)]
    [InlineData(VmStartStage.Booting)]
    [InlineData(VmStartStage.Running)]
    public async Task AFailingHandlerEndsTheStart(VmStartStage stage)
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        using TestArchive archive = await NewImageAsync(ct);
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, cancellationToken: ct);
        LinuxVmOptions options = Alpine with
        {
            Image = ImageRef.FromArchive(archive.FilePath),
            TempDisk = disk,
        };
        IOException failure = new("The pipe is closed.");
        IOException e = await Assert.ThrowsAsync<IOException>(() =>
            LinuxVm.StartAsync(options, p => _ = p.Stage == stage ? throw failure : 0, ct)
        );
        Assert.Same(failure, e);
        // The disk is free again only when its VM is gone.
        await using LinuxVm next = await LinuxVm.StartAsync(options, ct);
        Assert.Equal(0, (await next.ExecAsync(["true"], ct)).ExitCode);
    }

    /// <summary>Alpine and a layer that no other image has: 20 MB, so that there is something to measure.</summary>
    private static Task<TestArchive> NewImageAsync(CancellationToken ct) =>
        TestArchive.CreateAsync(
            async (path, _) =>
            {
                await using FileStream file = File.Create(path);
                await using TarWriter tar = new(file);
                byte[] content = new byte[20 << 20];
                Random.Shared.NextBytes(content);
                await tar.WriteEntryAsync(
                    new PaxTarEntry(TarEntryType.RegularFile, "random.bin")
                    {
                        DataStream = new MemoryStream(content),
                    },
                    ct
                );
            },
            ct
        );
}
