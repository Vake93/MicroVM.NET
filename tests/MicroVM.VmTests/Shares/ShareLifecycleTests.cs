namespace MicroVM.VmTests.Shares;

/// <summary>Shares across start and stop: validation, failed mounts, and data written just before stopping.</summary>
[Trait("Category", "Vm")]
public sealed class ShareLifecycleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("microvm-sharelife-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Timeout(int seconds = 180) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task WritesAreOnTheHostOnceStopReturns()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Shares = { new(_root, "/data") },
            },
            ct
        );
        string guestHash;
        try
        {
            // Written without sync; the shutdown path unmounts and syncs.
            guestHash = (
                await vm.ExecAsync(
                    [
                        "sh",
                        "-c",
                        "dd if=/dev/urandom of=/data/last bs=1M count=64 2>/dev/null && echo done > /data/small && sha256sum /data/last | cut -d' ' -f1",
                    ],
                    ct
                )
            ).StandardOutput.Trim();
            await vm.StopAsync(cancellationToken: ct);
        }
        finally
        {
            await vm.DisposeAsync();
        }
        Assert.Equal(VmState.Stopped, vm.State);
        Assert.Equal("done\n", await File.ReadAllTextAsync(Path.Combine(_root, "small"), ct));
        Assert.Equal(guestHash, await TestImages.HashFileAsync(Path.Combine(_root, "last"), ct));
    }

    /// <summary>A parent must not hide the share inside it, and the agent's own /etc files must not land on the host.</summary>
    [Fact]
    public async Task SharesCanLieInsideEachOtherAndOverEtc()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        string outer = Directory.CreateDirectory(Path.Combine(_root, "outer")).FullName;
        string inner = Directory.CreateDirectory(Path.Combine(_root, "inner")).FullName;
        string etc = Directory.CreateDirectory(Path.Combine(_root, "etc")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outer, "o.txt"), "outer\n", ct);
        await File.WriteAllTextAsync(Path.Combine(inner, "i.txt"), "inner\n", ct);
        await File.WriteAllTextAsync(Path.Combine(etc, "mine"), "mine\n", ct);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Network = null,
                Shares =
                {
                    new(inner, "/data/inner"), // before its parent
                    new(outer, "/data"),
                    new(etc, "/etc"),
                },
            },
            ct
        );
        Assert.Equal(
            "outer\ninner\nmine\n",
            await vm.ShAsync("cat /data/o.txt /data/inner/i.txt; ls -A /etc", ct)
        );
        Assert.Equal(["mine"], HostFolder.Names(etc));
    }

    [Fact]
    public async Task BadShareOptionsFailBeforeBooting()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        HashSet<string> foldersBefore = RunFolders.Snapshot();
        async Task<ArgumentException> StartWith(params Share[] shares) =>
            await Assert.ThrowsAsync<ArgumentException>(() =>
                LinuxVm.StartAsync(
                    new LinuxVmOptions
                    {
                        Image = "alpine",
                        StartMainProcess = false,
                        Shares = [.. shares],
                    },
                    ct
                )
            );

        string missing = Path.Combine(_root, "missing");
        Assert.Contains(
            "does not exist",
            (await StartWith(new Share(missing, "/data"))).Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "must be absolute",
            (await StartWith(new Share(_root, "data"))).Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "more than one share",
            (await StartWith(new Share(_root, "/data"), new Share(_root, "/data/"))).Message,
            StringComparison.Ordinal
        );
        await RunFolders.AssertNoneLeftBehindAsync(foldersBefore, ct);
    }

    [Fact]
    public async Task AMountPointThatIsAFileInTheImageFailsStartClearly()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        HashSet<string> foldersBefore = RunFolders.Snapshot();
        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    StartMainProcess = false,
                    Shares = { new(_root, "/etc/hostname") }, // a file in the image
                },
                ct
            )
        );
        TestContext.Current.TestOutputHelper?.WriteLine(e.Message);
        Assert.Contains("/etc/hostname", e.Message, StringComparison.Ordinal);
        Assert.Contains("not a directory", e.Message, StringComparison.Ordinal);
        await HostDriver.AssertNoOwnOpenVmmAsync(ct);
        await RunFolders.AssertNoneLeftBehindAsync(foldersBefore, ct);
    }
}
