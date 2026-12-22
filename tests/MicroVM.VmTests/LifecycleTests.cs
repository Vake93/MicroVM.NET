using MicroVM.Tests;

namespace MicroVM.VmTests;

/// <summary>M2: main process, stop, crash and leak behaviour (SPEC section 5, Behaviour).</summary>
[Trait("Category", "Vm")]
public class LifecycleTests
{
    static CancellationToken Timeout(int seconds = 120) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    internal static string RunDirectoryRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm",
            "r"
        );

    internal static HashSet<string> RunDirectories() =>
        Directory.Exists(RunDirectoryRoot) ? [.. Directory.GetDirectories(RunDirectoryRoot)] : [];

    /// <summary>openvmm processes this test process started. Other tests or tools may run their own; those don't count.</summary>
    static List<Process> OwnOpenVmm() =>
        [
            .. ContainmentTests
                .DescendantProcessIds(Environment.ProcessId)
                .Select(ContainmentTests.TryGetProcess)
                .OfType<Process>()
                .Where(p => p.ProcessName == "openvmm"),
        ];

    /// <summary>A disposed VM's openvmm may take a moment to leave the process list.</summary>
    internal static async Task AssertNoOwnOpenVmmAsync(CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (OwnOpenVmm() is { Count: > 0 } left)
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10))
                Assert.Fail(
                    "openvmm processes started by this test process are still running: "
                        + string.Join(", ", left.Select(p => $"PID {p.Id}"))
                );
            await Task.Delay(100, ct);
        }
    }

    [Fact]
    public async Task KernelPanicGivesVmFailedExceptionWithThePanicText()
    {
        VmTest.RequireHypervisor();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", Command = [] },
            Timeout()
        );

        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["sh", "-c", "echo c > /proc/sysrq-trigger; sleep 30"], Timeout())
        );
        Assert.Contains("Kernel panic", e.ConsoleTail, StringComparison.Ordinal);
        Assert.Equal(VmState.Crashed, vm.State);

        // Later calls fail the same way; nothing hangs.
        VmFailedException again = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["true"], Timeout())
        );
        Assert.Contains("Kernel panic", again.ConsoleTail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheVmKeepsRunningAfterTheMainProcessExits()
    {
        VmTest.RequireHypervisor();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["sh", "-c", "echo main-output; exit 7"],
            },
            Timeout()
        );
        VmProcess main = Require.NotNull(vm.MainProcess);
        Assert.Equal(7, await main.WaitForExitAsync(Timeout()));
        Assert.Equal(
            "main-output\n",
            await new StreamReader(main.StandardOutput).ReadToEndAsync(Timeout())
        );

        Assert.Equal(VmState.Running, vm.State);
        Assert.Equal(
            new ExecResult(0, "still here\n", ""),
            await vm.ExecAsync(["echo", "still here"], Timeout())
        );
    }

    [Fact]
    public async Task ImageEntrypointAndCmdRunWhenNoCommandIsGiven()
    {
        VmTest.RequireHypervisor();
        // alpine's Cmd is ["/bin/sh"]: with stdin open it waits; closing stdin ends it.
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine" },
            Timeout()
        );
        VmProcess main = Require.NotNull(vm.MainProcess);
        await main.StandardInput.WriteAsync("echo from-image-cmd\nexit 4\n"u8.ToArray(), Timeout());
        Assert.Equal(4, await main.WaitForExitAsync(Timeout()));
        Assert.Equal(
            "from-image-cmd\n",
            await new StreamReader(main.StandardOutput).ReadToEndAsync(Timeout())
        );
    }

    [Fact]
    public async Task StopSendsSigtermThenPowersOff()
    {
        VmTest.RequireHypervisor();
        LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command =
                [
                    "sh",
                    "-c",
                    "trap 'echo got-term; exit 0' TERM; echo ready; while :; do sleep 0.05; done",
                ],
            },
            Timeout()
        );
        await using (vm)
        {
            VmProcess main = Require.NotNull(vm.MainProcess);
            StreamReader reader = new(main.StandardOutput);
            Assert.Equal("ready", await reader.ReadLineAsync(Timeout()));

            Stopwatch sw = Stopwatch.StartNew();
            await vm.StopAsync(TimeSpan.FromSeconds(10), Timeout());
            sw.Stop();

            Assert.Equal(VmState.Stopped, vm.State);
            Assert.Equal(0, await main.WaitForExitAsync(Timeout()));
            Assert.Equal("got-term", await reader.ReadLineAsync(Timeout()));
            Assert.True(
                sw.Elapsed < TimeSpan.FromSeconds(8),
                $"StopAsync took {sw.Elapsed.TotalSeconds:F1} s although the process exited on SIGTERM."
            );
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                vm.ExecAsync(["true"], Timeout())
            );
        }
    }

    [Fact]
    public async Task StopKillsAProcessThatIgnoresSigterm()
    {
        VmTest.RequireHypervisor();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["sh", "-c", "trap '' TERM; while :; do sleep 0.05; done"],
            },
            Timeout()
        );
        Stopwatch sw = Stopwatch.StartNew();
        await vm.StopAsync(TimeSpan.FromSeconds(1), Timeout());
        Assert.Equal(VmState.Stopped, vm.State);
        Assert.Equal(128 + 9, await Require.NotNull(vm.MainProcess).WaitForExitAsync(Timeout()));
        Assert.True(
            sw.Elapsed < TimeSpan.FromSeconds(10),
            $"StopAsync took {sw.Elapsed.TotalSeconds:F1} s with a 1 s grace period."
        );
    }

    [Fact]
    public async Task HundredStartStopCyclesLeakNothing()
    {
        VmTest.RequireHypervisor();
        const int cycles = 100;
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(20));
        LinuxVmOptions options = new() { Image = "alpine", Command = [] };

        // Warm up once, so caches, the thread pool and lazily loaded code don't count as leaks.
        await using (LinuxVm warm = await LinuxVm.StartAsync(options, ct))
            await warm.ExecAsync(["true"], ct);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Process self = Process.GetCurrentProcess();
        self.Refresh();
        int handlesBefore = self.HandleCount;
        HashSet<string> dirsBefore = RunDirectories();
        HashSet<string> tempBefore = [.. Directory.GetFileSystemEntries(Path.GetTempPath())];

        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < cycles; i++)
        {
            await using LinuxVm vm = await LinuxVm.StartAsync(options, ct);
            ExecResult r = await vm.ExecAsync(
                ["echo", i.ToString(CultureInfo.InvariantCulture)],
                ct
            );
            Assert.Equal($"{i}\n", r.StdOut);
            if (i % 2 == 0)
                await vm.StopAsync(ct: ct); // half stop explicitly, half only dispose
        }
        sw.Stop();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        await Task.Delay(1000, ct);
        self.Refresh();
        int handleGrowth = self.HandleCount - handlesBefore;
        List<string> newDirs = [.. RunDirectories().Except(dirsBefore)];
        // Names, not counts: a failure must say what appeared. Anything else writing to %TEMP% meanwhile shows up here too.
        List<string> newTemp =
        [
            .. Directory.GetFileSystemEntries(Path.GetTempPath()).Except(tempBefore),
        ];
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{cycles} cycles in {sw.Elapsed.TotalSeconds:F0} s ({sw.Elapsed.TotalMilliseconds / cycles:F0} ms each); handles {handlesBefore} -> {self.HandleCount}; new temp entries {newTemp.Count}"
        );

        await AssertNoOwnOpenVmmAsync(TestContext.Current.CancellationToken);
        Assert.True(newDirs.Count == 0, "VM folders left behind:\n" + string.Join('\n', newDirs));
        Assert.True(
            handleGrowth < 50,
            $"Handle count grew by {handleGrowth} over {cycles} cycles."
        );
        Assert.True(
            newTemp.Count == 0,
            "New entries in the temp directory:\n" + string.Join('\n', newTemp.Select(Describe))
        );

        static string Describe(string path)
        {
            FileSystemInfo info = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : new FileInfo(path);
            return $"{path} (created {info.CreationTime:HH:mm:ss.fff})";
        }
    }

    [Fact]
    public async Task FailedStartsLeaveNothingBehind()
    {
        VmTest.RequireHypervisor();
        HashSet<string> dirsBefore = RunDirectories();

        await Assert.ThrowsAsync<ImageException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "library/this-image-does-not-exist-microvm" },
                Timeout()
            )
        );

        VmFailedException timeout = await Assert.ThrowsAsync<VmFailedException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Command = [],
                    StartTimeout = TimeSpan.FromMilliseconds(1),
                },
                Timeout()
            )
        );
        Assert.Contains("StartTimeout", timeout.Message, StringComparison.Ordinal);

        using (CancellationTokenSource cts = new())
        {
            Task<LinuxVm> start = LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "alpine", Command = [] },
                cts.Token
            );
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await cts.CancelAsync();
            try
            {
                await using LinuxVm vm = await start;
            } // it may have finished before the cancel
            catch (OperationCanceledException) { }
        }

        await Task.Delay(500, TestContext.Current.CancellationToken);
        await AssertNoOwnOpenVmmAsync(TestContext.Current.CancellationToken);
        Assert.Empty(RunDirectories().Except(dirsBefore));
    }
}
