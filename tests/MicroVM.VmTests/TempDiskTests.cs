using MicroVM.VmTests.Shares;

namespace MicroVM.VmTests;

/// <summary>What the guest writes goes to a <see cref="TempDisk"/> instead of its memory (SPEC D8).</summary>
[Trait("Category", "Vm")]
public sealed class TempDiskTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("microvm-disk-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static CancellationToken Timeout() => VmTest.Timeout(TimeSpan.FromMinutes(3));

    private static LinuxVmOptions With(TempDisk? disk, string image = "alpine") =>
        new()
        {
            Image = image,
            StartMainProcess = false,
            MemoryMb = 256,
            Network = null,
            TempDisk = disk,
        };

    /// <summary>Runs a script that must succeed, and returns its output.</summary>
    private static async Task<string> RunAsync(LinuxVm vm, string script, CancellationToken ct)
    {
        ExecResult r = await vm.ExecAsync(["sh", "-c", "set -e; " + script], ct);
        Assert.True(
            r.ExitCode == 0,
            $"{script}\nexit code {r.ExitCode}: {r.StandardOutput}{r.StandardError}"
        );
        return r.StandardOutput;
    }

    /// <summary>The flag ext4 clears while it is mounted and sets again when it is cleanly unmounted.</summary>
    private static async Task<bool> IsCleanAsync(TempDisk disk, CancellationToken ct)
    {
        await using TempDisk.Attachment use = disk.Attach();
        await using FileStream file = new(
            use.Path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete
        );
        file.Position = 1024 + 0x3A;
        byte[] state = new byte[2];
        await file.ReadExactlyAsync(state, ct);
        return (state[0] & 1) != 0;
    }

    [Fact]
    public async Task TheGuestCanWriteMoreThanItsMemory()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using TempDisk disk = await TempDisk.CreateAsync(4L << 30, _dir, ct);
        await using LinuxVm vm = await LinuxVm.StartAsync(With(disk), ct);
        foreach (string folder in new[] { "/root", "/tmp" })
        {
            string sums = await RunAsync(
                vm,
                $"head -c 20000000 /dev/urandom > /dev/shm/part; cd {folder}; for i in $(seq 20); do cat /dev/shm/part; done > big; "
                    + "for i in $(seq 20); do cat /dev/shm/part; done | sha256sum; echo 3 > /proc/sys/vm/drop_caches; sha256sum < big; stat -c %s big",
                ct
            );
            string[] lines = sums.Split('\n');
            Assert.Equal(lines[0], lines[1]);
            Assert.Equal("400000000", lines[2]);
        }
    }

    /// <summary>The disk changes where files are kept, and nothing else that a program could notice.</summary>
    [Fact]
    public async Task RootAndTmpLookAsTheyDoInMemory()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        const string script =
            "stat -c '%n %a %u %g %Y' /; stat -c '%n %a %u %g' /tmp /dev/shm; "
            + "grep -E '^[^ ]+ /(tmp|dev/shm)? ' /proc/mounts | cut -d' ' -f2; "
            + "for o in nosuid nodev; do grep ' /tmp ' /proc/mounts | grep -c $o; done; ls -A /tmp; "
            + "echo changed >> /etc/os-release; tail -1 /etc/os-release; rm /bin/ls; test ! -e /bin/ls; "
            + "su nobody -s /bin/sh -c 'echo hi > /tmp/mine && stat -c %U /tmp/mine'";
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        string onDisk;
        await using (LinuxVm vm = await LinuxVm.StartAsync(With(disk), ct))
        {
            string mounts = await RunAsync(vm, "cat /proc/mounts", ct);
            Assert.Contains(" /tmp ext4 ", mounts, StringComparison.Ordinal);
            onDisk = await RunAsync(vm, script, ct);
        }
        await using LinuxVm inMemory = await LinuxVm.StartAsync(With(null), ct);
        Assert.Equal(await RunAsync(inMemory, script, ct), onDisk);
    }

    [Fact]
    public async Task TheNextVmFindsTheFiles()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        string shared = Directory.CreateDirectory(Path.Combine(_dir, "share")).FullName;
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        Assert.True(await IsCleanAsync(disk, ct));

        LinuxVm first = await LinuxVm.StartAsync(
            With(disk) with
            {
                Shares = [new Share(shared, "/mnt/share")],
            },
            ct
        );
        // What could keep the disk busy at shutdown: a daemon with an open file, and mounts below it.
        await RunAsync(
            first,
            "echo kept > /root/file; echo kept > /tmp/file; rm /etc/motd; chmod 700 /; "
                + "mkdir /root/m; mount -t tmpfs none /root/m; mount --bind /root /mnt; "
                + "(setsid tail -f /dev/null >> /root/open 2>&1 < /dev/null &)",
            ct
        );
        await first.StopAsync(TimeSpan.FromSeconds(1), ct);
        Assert.True(await IsCleanAsync(disk, ct));

        await using LinuxVm second = await LinuxVm.StartAsync(With(disk), ct);
        await first.DisposeAsync(); // must not release the disk that the second VM now has
        Assert.Throws<InvalidOperationException>(() => disk.Attach());
        Assert.Equal(
            "kept\nkept\n700\n",
            await RunAsync(
                second,
                "cat /root/file /tmp/file; test ! -e /etc/motd; stat -c %a /",
                ct
            )
        );
    }

    /// <summary>
    /// Killed processes can take a while to go: here one that frees a lot of memory and holds a deleted file, and one
    /// that keeps writing. The VM must not power off before the file system is unmounted.
    /// </summary>
    [Fact]
    public async Task AStopWithBusyProcessesLeavesACleanFileSystem()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using TempDisk disk = await TempDisk.CreateAsync(4L << 30, _dir, ct);
        for (int i = 0; i < 3; i++)
        {
            await using LinuxVm vm = await LinuxVm.StartAsync(
                With(disk) with
                {
                    MemoryMb = 1024,
                },
                ct
            );
            await RunAsync(
                vm,
                "trap '' TERM; cd /root; head -c 5000000 /dev/zero > deleted; "
                    + "(setsid awk 'BEGIN { s = sprintf(\"%1000000s\", \"x\"); for (i = 0; i < 9; i++) s = s s; "
                    + "print \"ready\" > \"ready\"; close(\"ready\"); while (1) system(\"sleep 1\") }' "
                    + "< deleted > /dev/null 2>&1 &); "
                    + "(setsid sh -c 'while :; do head -c 100000 /dev/zero >> log; done' < /dev/null > /dev/null 2>&1 &); "
                    + "until test -e ready; do sleep 0.1; done; rm deleted ready",
                ct
            );
            await vm.StopAsync(TimeSpan.FromMilliseconds(200), ct);
            Assert.True(await IsCleanAsync(disk, ct), $"stop {i + 1}");
        }
    }

    /// <summary>The library leaves this to the caller: files changed under the first image stay changed.</summary>
    [Fact]
    public async Task ItCanBeUsedWithAnotherImage()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        await using (LinuxVm vm = await LinuxVm.StartAsync(With(disk), ct))
            await RunAsync(vm, "echo kept > /root/file", ct);
        await using LinuxVm other = await LinuxVm.StartAsync(With(disk, "debian:stable-slim"), ct);
        Assert.Equal(
            "kept\n",
            await RunAsync(other, "test -e /etc/debian_version; cat /root/file", ct)
        );
    }

    /// <summary>A disk left by a crash can be used again too. Files that were synced are there.</summary>
    [Fact]
    public async Task ItCanBeUsedAfterACrash()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        await using (LinuxVm vm = await LinuxVm.StartAsync(With(disk), ct))
        {
            await RunAsync(vm, "echo kept > /root/file; sync", ct);
            await Assert.ThrowsAsync<VmFailedException>(() =>
                vm.ExecAsync(["sh", "-c", "echo c > /proc/sysrq-trigger; sleep 60"], ct)
            );
            // Its openvmm still has the file open.
            Assert.Throws<InvalidOperationException>(() => disk.Attach());
        }
        Assert.False(await IsCleanAsync(disk, ct));
        await using LinuxVm next = await LinuxVm.StartAsync(With(disk), ct);
        Assert.Equal("kept\n", await RunAsync(next, "cat /root/file", ct));
    }

    [Fact]
    public async Task ASecondVmAtTheSameTimeIsRefused()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        await using LinuxVm vm = await LinuxVm.StartAsync(With(disk), ct);
        InvalidOperationException e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LinuxVm.StartAsync(With(disk), ct)
        );
        Assert.Contains("in use by another VM", e.Message, StringComparison.Ordinal);
        await RunAsync(vm, "echo fine > /root/file", ct);
    }

    [Fact]
    public async Task AMainProcessThatCannotStartLeavesACleanFileSystem()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        await Assert.ThrowsAsync<ProcessStartException>(() =>
            LinuxVm.StartAsync(
                With(disk) with
                {
                    StartMainProcess = true,
                    Command = ["no-such-command"],
                },
                ct
            )
        );
        Assert.True(await IsCleanAsync(disk, ct));
    }

    [Fact]
    public async Task AFailedStartReleasesTheDisk()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        // Before the VM exists, and after.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            LinuxVm.StartAsync(With(disk) with { MemoryMb = 1 }, ct)
        );
        await Assert.ThrowsAsync<VmFailedException>(() =>
            LinuxVm.StartAsync(With(disk) with { StartTimeout = TimeSpan.FromTicks(1) }, ct)
        );
        await using LinuxVm vm = await LinuxVm.StartAsync(With(disk), ct);
        await RunAsync(vm, "echo fine > /root/file", ct);
    }

    [Fact]
    public async Task DisposedFirstItIsDeletedWhenTheVmStops()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        TempDisk disk = await TempDisk.CreateAsync(1L << 30, _dir, ct);
        await using (LinuxVm vm = await LinuxVm.StartAsync(With(disk), ct))
        {
            await disk.DisposeAsync();
            await RunAsync(
                vm,
                "echo fine > /root/file; sync; echo 3 > /proc/sys/vm/drop_caches; cat /root/file",
                ct
            );
        }
        Assert.Empty(Directory.GetFiles(_dir));
    }

    /// <summary>
    /// On Linux and macOS the file has no name from the start, so there this only checks that the VM works.
    /// </summary>
    [Fact]
    public async Task KillingTheAppDeletesTheFile()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using PipedVmApp app = PipedVmApp.StartWithTempDisk(_dir);
        await app.WriteLineAsync("echo x > /root/file && echo READY-$((1+1))", ct);
        await app.WaitForOutputAsync("READY-2", ct);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, Directory.GetFiles(_dir).Length);
        List<string> liveFolders = [.. RunFolders.Snapshot().Where(RunFolders.InUse)];
        try
        {
            await app.KillAsync(ct);
            bool deleted = await FolderWatch.UntilAsync(
                _dir,
                () => Directory.GetFiles(_dir).Length == 0,
                TimeSpan.FromSeconds(10),
                ct
            );
            Assert.True(deleted, "The file is still there.");
        }
        finally
        {
            RunFolders.DeleteDead(liveFolders); // the killed app couldn't
        }
    }

    [Fact]
    public async Task ADriveWithoutSparseFilesIsRefused()
    {
        string? folder = Environment.GetEnvironmentVariable(NonNtfsShareVmFixture.Variable);
        Assert.SkipWhen(
            string.IsNullOrEmpty(folder),
            $"Set {NonNtfsShareVmFixture.Variable} to a folder on a FAT32 or exFAT volume."
        );
        int before = Directory.GetFiles(folder).Length;
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            TempDisk.CreateAsync(1L << 30, folder, Timeout())
        );
        Assert.Contains("sparse", e.Message, StringComparison.Ordinal);
        Assert.Equal(before, Directory.GetFiles(folder).Length);
    }
}
