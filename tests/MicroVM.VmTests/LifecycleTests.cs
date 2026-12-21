using System.Diagnostics;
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
        Directory.Exists(RunDirectoryRoot)
            ? Directory.GetDirectories(RunDirectoryRoot).ToHashSet()
            : [];

    /// <summary>openvmm processes this test process started. Other tests or tools may run their own; those don't count.</summary>
    static int OwnOpenVmmCount() =>
        ContainmentTests
            .ChildProcessIds(Environment.ProcessId)
            .Select(ContainmentTests.TryGetProcess)
            .OfType<Process>()
            .Count(p => p.ProcessName == "openvmm");

    /// <summary>A disposed VM's openvmm may take a moment to leave the process list.</summary>
    internal static async Task AssertNoOwnOpenVmmAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (OwnOpenVmmCount() > 0)
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10))
                Assert.Fail(
                    $"{OwnOpenVmmCount()} openvmm process(es) started by this test process are still running."
                );
            await Task.Delay(100, ct);
        }
    }

    [Fact]
    public async Task KernelPanicGivesVmFailedExceptionWithThePanicText()
    {
        VmTest.RequireHypervisor();
        await using var vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", Command = [] },
            Timeout()
        );

        var e = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["sh", "-c", "echo c > /proc/sysrq-trigger; sleep 30"], Timeout())
        );
        Assert.Contains("Kernel panic", e.ConsoleTail, StringComparison.Ordinal);
        Assert.Equal(VmState.Crashed, vm.State);

        // Later calls fail the same way; nothing hangs.
        var again = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["true"], Timeout())
        );
        Assert.Contains("Kernel panic", again.ConsoleTail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheVmKeepsRunningAfterTheMainProcessExits()
    {
        VmTest.RequireHypervisor();
        await using var vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["sh", "-c", "echo main-output; exit 7"],
            },
            Timeout()
        );
        var main = Require.NotNull(vm.MainProcess);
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
        await using var vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine" },
            Timeout()
        );
        var main = Require.NotNull(vm.MainProcess);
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
        var vm = await LinuxVm.StartAsync(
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
            var main = Require.NotNull(vm.MainProcess);
            var reader = new StreamReader(main.StandardOutput);
            Assert.Equal("ready", await reader.ReadLineAsync(Timeout()));

            var sw = Stopwatch.StartNew();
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
        await using var vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["sh", "-c", "trap '' TERM; while :; do sleep 0.05; done"],
            },
            Timeout()
        );
        var sw = Stopwatch.StartNew();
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
        var ct = VmTest.Timeout(TimeSpan.FromMinutes(20));
        var options = new LinuxVmOptions { Image = "alpine", Command = [] };

        // Warm up once, so caches, the thread pool and lazily loaded code don't count as leaks.
        await using (var warm = await LinuxVm.StartAsync(options, ct))
            await warm.ExecAsync(["true"], ct);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var self = Process.GetCurrentProcess();
        self.Refresh();
        var handlesBefore = self.HandleCount;
        var dirsBefore = RunDirectories();
        var tempBefore = Directory.GetFileSystemEntries(Path.GetTempPath()).Length;

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < cycles; i++)
        {
            await using var vm = await LinuxVm.StartAsync(options, ct);
            var r = await vm.ExecAsync(
                ["echo", i.ToString(System.Globalization.CultureInfo.InvariantCulture)],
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
        var handleGrowth = self.HandleCount - handlesBefore;
        var newDirs = RunDirectories().Except(dirsBefore).ToList();
        var tempGrowth = Directory.GetFileSystemEntries(Path.GetTempPath()).Length - tempBefore;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{cycles} cycles in {sw.Elapsed.TotalSeconds:F0} s ({sw.Elapsed.TotalMilliseconds / cycles:F0} ms each); handles {handlesBefore} -> {self.HandleCount}; temp entries {tempGrowth:+#;-#;0}"
        );

        await AssertNoOwnOpenVmmAsync(TestContext.Current.CancellationToken);
        Assert.Empty(newDirs);
        Assert.True(
            handleGrowth < 50,
            $"Handle count grew by {handleGrowth} over {cycles} cycles."
        );
        Assert.True(tempGrowth <= 0, $"The temp directory has {tempGrowth} new entries.");
    }

    [Fact]
    public async Task FailedStartsLeaveNothingBehind()
    {
        VmTest.RequireHypervisor();
        var dirsBefore = RunDirectories();

        await Assert.ThrowsAsync<ImageException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "library/this-image-does-not-exist-microvm" },
                Timeout()
            )
        );

        var timeout = await Assert.ThrowsAsync<VmFailedException>(() =>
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

        using (var cts = new CancellationTokenSource())
        {
            var start = LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "alpine", Command = [] },
                cts.Token
            );
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await cts.CancelAsync();
            try
            {
                await using var vm = await start;
            } // it may have finished before the cancel
            catch (OperationCanceledException) { }
        }

        await Task.Delay(500, TestContext.Current.CancellationToken);
        await AssertNoOwnOpenVmmAsync(TestContext.Current.CancellationToken);
        Assert.Empty(RunDirectories().Except(dirsBefore));
    }
}
