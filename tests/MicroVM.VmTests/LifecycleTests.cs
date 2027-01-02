using MicroVM.Hosting;
using MicroVM.Tests;

namespace MicroVM.VmTests;

/// <summary>Main process, stop, crash and leak behaviour (SPEC section 5, Behaviour).</summary>
[Trait("Category", "Vm")]
public class LifecycleTests
{
    private static CancellationToken Timeout(int seconds = 120) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task TheGuestHasTheCpusMemoryAndKernelArgumentsOfTheOptions()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Cpus = 2,
                MemoryMb = 300,
                KernelArguments = ["loglevel=7"],
            },
            ct
        );
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", "nproc; awk '/^MemTotal/ { print $2 }' /proc/meminfo; cat /proc/cmdline"],
            ct
        );
        string[] lines = r.StandardOutput.Split('\n');
        TestContext.Current.TestOutputHelper?.WriteLine(r.StandardOutput);
        Assert.Equal("2", lines[0]);
        // In KiB, without what the kernel keeps for itself. The default of 512 MB would be more.
        Assert.InRange(int.Parse(lines[1], CultureInfo.InvariantCulture), 200 * 1024, 300 * 1024);
        Assert.Contains("loglevel=7", lines[2].Split(' '));
    }

    /// <summary>Far more than the buffers hold. Any other process would wait for a reader.</summary>
    [Fact]
    public async Task TheMainProcessDoesNotWaitForSomebodyToReadItsOutput()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["sh", "-c", "head -c 20000000 /dev/zero; exit 7"],
            },
            ct
        );
        Task<int> exit = Require.NotNull(vm.MainProcess).WaitForExitAsync(ct);
        Assert.Equal(7, await exit.WaitAsync(TimeSpan.FromSeconds(30), ct));
    }

    [Fact]
    public async Task KernelPanicGivesVmFailedExceptionWithThePanicText()
    {
        VmTest.RequireHypervisor();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", StartMainProcess = false },
            Timeout()
        );

        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["sh", "-c", "echo c > /proc/sysrq-trigger; sleep 30"], Timeout())
        );
        Assert.Contains("Kernel panic", e.ConsoleTail, StringComparison.Ordinal);
        Assert.Equal(VmState.Crashed, vm.State);

        VmFailedException again = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["true"], Timeout())
        );
        Assert.Contains("Kernel panic", again.ConsoleTail, StringComparison.Ordinal);
    }

    /// <summary>In an app of its own, because .NET reads the variable once per process. Nothing listens on port 9.</summary>
    [Fact]
    public async Task AProxySetOnTheHostDoesNotStopAVmFromStarting()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using PipedVmApp app = PipedVmApp.StartWithHttpProxy(
            "http://127.0.0.1:9",
            "echo",
            "guest is up"
        );
        await app.WaitForOutputAsync("guest is up", ct);
        // The app waits for a line before it stops the VM. Sent any sooner, the line could go to echo.
        await app.WaitForStatusAsync("Shell exited with code 0.", ct);
        await app.WriteLineAsync("done", ct);
        Assert.Equal(0, await app.WaitForExitAsync(ct));
    }

    [Fact]
    public async Task AHostFileThatCannotBeReadGivesALinuxVmException()
    {
        VmTest.RequireHypervisor();
        string dir = Directory.CreateTempSubdirectory("microvm-locked-").FullName;
        try
        {
            // The real one, as it starts while the image is prepared.
            string openVmm = HostPlatforms.Current.OpenVmmFileName;
            File.Copy(Path.Combine(Tools.RuntimeDirectory, openVmm), Path.Combine(dir, openVmm));
            File.WriteAllText(Path.Combine(dir, RuntimeAssets.KernelName), "");
            using FileStream locked = new(
                Path.Combine(dir, "init"),
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None
            );
            LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
                LinuxVm.StartAsync(
                    new LinuxVmOptions { Image = "alpine", RuntimeDirectory = dir },
                    Timeout()
                )
            );
            Assert.StartsWith("Preparing the image failed: ", e.Message, StringComparison.Ordinal);
            Assert.Contains(locked.Name, e.Message, StringComparison.Ordinal);
        }
        finally
        {
            await DeleteWithOpenVmmAsync(dir, Timeout());
        }
    }

    /// <summary>Windows can refuse to delete a program for a moment after its process has ended, and gives no notice.</summary>
    private static async Task DeleteWithOpenVmmAsync(string folder, CancellationToken ct)
    {
        const int Attempts = 50;
        using PeriodicTimer pace = new(TimeSpan.FromMilliseconds(100));
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception e)
                when (attempt < Attempts && e is IOException or UnauthorizedAccessException)
            {
                await pace.WaitForNextTickAsync(ct);
            }
        }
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
        IVmProcess main = Require.NotNull(vm.MainProcess);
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

    /// <summary>nginx's image has an entrypoint that logs what it does, and then runs its arguments.</summary>
    [Theory]
    [InlineData(null, new[] { "nginx", "-v" }, "docker-entrypoint.sh: Configuration complete")]
    [InlineData(new string[0], new[] { "echo", "alone" }, "alone")]
    [InlineData(new[] { "echo", "no", "arguments" }, null, "no arguments")]
    public async Task EntrypointAndCommandWorkAsInDocker(
        string[]? entrypoint,
        string[]? command,
        string expected
    )
    {
        VmTest.RequireHypervisor();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "nginx:alpine",
                Entrypoint = entrypoint,
                Command = command,
                Network = null,
            },
            Timeout()
        );
        IVmProcess main = Require.NotNull(vm.MainProcess);
        Assert.Equal(0, await main.WaitForExitAsync(Timeout()));
        string output = await new StreamReader(main.StandardOutput).ReadToEndAsync(Timeout());
        if (entrypoint is null)
            Assert.Contains(expected, output, StringComparison.Ordinal);
        else
            Assert.Equal(expected + "\n", output);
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
        IVmProcess main = Require.NotNull(vm.MainProcess);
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
            IVmProcess main = Require.NotNull(vm.MainProcess);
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

    /// <summary>As for a server's connection (ConnectTests). The app reads it at once, or only when the VM is gone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatAProcessWritesWhileTheVmStopsArrives(bool readsDuringTheStop)
    {
        const int Size = 4_000_000;
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Network = null,
            },
            ct
        );
        await using IVmProcess p = await vm.StartProcessAsync(
            [
                "sh",
                "-c",
                $"trap 'head -c {Size} /dev/zero; exit 3' TERM; echo ready; sleep 1000 & wait",
            ],
            ct
        );
        await p.StandardOutput.ReadExactlyAsync(new byte["ready\n".Length], ct);
        using MemoryStream output = new();
        Task? during = readsDuringTheStop ? p.StandardOutput.CopyToAsync(output, ct) : null;
        await vm.StopAsync(TimeSpan.FromSeconds(10), ct);
        await (during ?? p.StandardOutput.CopyToAsync(output, ct));
        Assert.Equal(Size, output.Length);
        Assert.Equal(3, await p.WaitForExitAsync(ct));
    }

    [Fact]
    public async Task StopKillsAProcessThatIgnoresSigterm()
    {
        VmTest.RequireHypervisor();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["sh", "-c", "trap '' TERM; echo ready; while :; do sleep 0.05; done"],
            },
            Timeout()
        );
        using StreamReader output = new(Require.NotNull(vm.MainProcess).StandardOutput);
        Assert.Equal("ready", await output.ReadLineAsync(Timeout())); // the trap is set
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
    public async Task AFileErrorDuringGuestSetupIsReported()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        // /etc is a file, so the agent can't write /etc/hosts and the like.
        using TestArchive image = await TestArchive.CreateAsync(
            async (layer, _) =>
            {
                await using FileStream f = File.Create(layer);
                RawTar.WriteFile(f, "etc", "not a folder"u8.ToArray(), 0x1A4, []);
                RawTar.WriteEnd(f);
            },
            ct
        );

        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = ImageRef.FromArchive(image.FilePath),
                    StartMainProcess = false,
                },
                ct
            )
        );
        Assert.Contains("Could not write /etc/", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedStartsLeaveNothingBehind()
    {
        VmTest.RequireHypervisor();
        HashSet<string> foldersBefore = RunFolders.Snapshot();

        await Assert.ThrowsAsync<ImageException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "library/this-image-does-not-exist-microvm" },
                Timeout()
            )
        );

        ProcessStartException main = await Assert.ThrowsAsync<ProcessStartException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "alpine", Command = ["no-such-command"] },
                Timeout()
            )
        );
        Assert.Equal("Could not start no-such-command: command not found.", main.Message);
        Assert.Equal(127, main.ExitCode);

        VmFailedException timeout = await Assert.ThrowsAsync<VmFailedException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    StartMainProcess = false,
                    StartTimeout = TimeSpan.FromMilliseconds(1),
                },
                Timeout()
            )
        );
        Assert.Contains("StartTimeout", timeout.Message, StringComparison.Ordinal);

        using (CancellationTokenSource cts = new())
        {
            Task<LinuxVm> start = LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "alpine", StartMainProcess = false },
                cts.Token
            );
            bool began = await FolderWatch.UntilAsync(
                RunFolders.Root,
                () => RunFolders.Snapshot().Except(foldersBefore).Any() || start.IsCompleted,
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken
            );
            Assert.True(began, "The start made no folder for its VM.");
            await cts.CancelAsync();
            try
            {
                await using LinuxVm vm = await start;
            } // it may have finished before the cancel
            catch (OperationCanceledException) { }
        }

        await HostDriver.AssertNoOwnOpenVmmAsync(TestContext.Current.CancellationToken);
        await RunFolders.AssertNoneLeftBehindAsync(
            foldersBefore,
            TestContext.Current.CancellationToken
        );
    }
}
