namespace MicroVM.VmTests.Shares;

/// <summary>Shares across start and stop: validation, failed mounts, and data written just before stopping.</summary>
[Trait("Category", "Vm")]
public sealed class ShareLifecycleTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("microvm-sharelife-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    static CancellationToken Timeout(int seconds = 180) =>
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
                Command = [],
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
            ).StdOut.Trim();
            await vm.StopAsync(ct: ct);
        }
        finally
        {
            await vm.DisposeAsync();
        }
        Assert.Equal(VmState.Stopped, vm.State);
        Assert.Equal("done\n", await File.ReadAllTextAsync(Path.Combine(_root, "small"), ct));
        await using FileStream f = File.OpenRead(Path.Combine(_root, "last"));
        Assert.Equal(guestHash, Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct)));
    }

    [Fact]
    public async Task BadShareOptionsFailBeforeBooting()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        HashSet<string> dirsBefore = LifecycleTests.RunDirectories();
        async Task<ArgumentException> StartWith(params Share[] shares) =>
            await Assert.ThrowsAsync<ArgumentException>(() =>
                LinuxVm.StartAsync(
                    new LinuxVmOptions
                    {
                        Image = "alpine",
                        Command = [],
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
        Assert.Empty(LifecycleTests.RunDirectories().Except(dirsBefore));
    }

    [Fact]
    public async Task AMountPointThatIsAFileInTheImageFailsStartClearly()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        HashSet<string> dirsBefore = LifecycleTests.RunDirectories();
        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Command = [],
                    Shares = { new(_root, "/etc/hostname") }, // a file in the image
                },
                ct
            )
        );
        TestContext.Current.TestOutputHelper?.WriteLine(e.Message);
        Assert.Contains("/etc/hostname", e.Message, StringComparison.Ordinal);
        Assert.Contains("not a directory", e.Message, StringComparison.Ordinal);
        await LifecycleTests.AssertNoOwnOpenVmmAsync(ct);
        Assert.Empty(LifecycleTests.RunDirectories().Except(dirsBefore));
    }
}
