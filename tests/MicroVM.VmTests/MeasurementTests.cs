namespace MicroVM.VmTests;

/// <summary>Tests that measure the whole test process (heap, handles, temp files) run alone, after the parallel ones.</summary>
[CollectionDefinition(nameof(Solo), DisableParallelization = true)]
public sealed class Solo;

/// <summary>Bounded memory and no leaks, measured with no other test running.</summary>
[Trait("Category", "Vm")]
[Collection(nameof(Solo))]
public class MeasurementTests
{
    [Fact]
    public async Task HundredMegabytesThroughStdinAndBackWithBoundedMemory()
    {
        VmTest.RequireHypervisor();
        const long total = 100L * 1024 * 1024;
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                MemoryMb = 512,
            },
            ct
        );
        await using VmProcess cat = await vm.StartProcessAsync(
            new ExecOptions { Command = ["cat"] },
            ct
        );

        // Live objects only: a forced collection leaves out garbage, which isn't buffering.
        long before = GC.GetTotalMemory(forceFullCollection: true);
        long peak = before;
        using CancellationTokenSource sampling = new();
        Task sampler = Task.Run(
            async () =>
            {
                while (!sampling.IsCancellationRequested)
                {
                    peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true));
                    try
                    {
                        await Task.Delay(50, sampling.Token);
                    }
                    catch (OperationCanceledException) { }
                }
            },
            CancellationToken.None
        );

        using IncrementalHash sentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Task writer = Task.Run(
            async () =>
            {
                Random rng = new(42);
                byte[] chunk = new byte[256 * 1024];
                for (long sent = 0; sent < total; sent += chunk.Length)
                {
                    rng.NextBytes(chunk);
                    sentHash.AppendData(chunk);
                    await cat.StandardInput.WriteAsync(chunk, ct);
                }
                await cat.StandardInput.DisposeAsync(); // EOF for cat
            },
            ct
        );

        using IncrementalHash receivedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long received = 0;
        byte[] buffer = new byte[128 * 1024];
        int n;
        Stopwatch sw = Stopwatch.StartNew();
        while ((n = await cat.StandardOutput.ReadAsync(buffer, ct)) > 0)
        {
            receivedHash.AppendData(buffer, 0, n);
            received += n;
        }
        await writer;
        Assert.Equal(0, await cat.WaitForExitAsync(ct));
        await sampling.CancelAsync();
        await sampler;

        Assert.Equal(total, received);
        Assert.Equal(sentHash.GetHashAndReset(), receivedHash.GetHashAndReset());

        // Host: nothing close to the 100 MB was buffered.
        double hostGrowthMb = (peak - before) / (1024.0 * 1024);
        // Guest: the agent's peak resident memory since boot.
        ExecResult status = await vm.ExecAsync(["cat", "/proc/1/status"], ct);
        long hwmKb = long.Parse(
            status
                .StdOut.Split('\n')
                .Single(l => l.StartsWith("VmHWM:", StringComparison.Ordinal))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1],
            CultureInfo.InvariantCulture
        );
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"100 MB round trip in {sw.Elapsed.TotalSeconds:F1} s; host live heap growth {hostGrowthMb:F1} MB; agent VmHWM {hwmKb / 1024.0:F1} MB"
        );
        Assert.True(
            hostGrowthMb < 48,
            $"Host live heap grew by {hostGrowthMb:F1} MB during the transfer."
        );
        Assert.True(hwmKb < 96 * 1024, $"The agent's peak RSS was {hwmKb / 1024.0:F1} MB.");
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
        HashSet<string> foldersBefore = RunFolders.Snapshot();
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
        // Names, not counts: a failure must say what appeared. Anything else writing to %TEMP% meanwhile shows up here too.
        List<string> newTemp =
        [
            .. Directory.GetFileSystemEntries(Path.GetTempPath()).Except(tempBefore),
        ];
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{cycles} cycles in {sw.Elapsed.TotalSeconds:F0} s ({sw.Elapsed.TotalMilliseconds / cycles:F0} ms each); handles {handlesBefore} -> {self.HandleCount}; new temp entries {newTemp.Count}"
        );

        await LifecycleTests.AssertNoOwnOpenVmmAsync(TestContext.Current.CancellationToken);
        await RunFolders.AssertNoneLeftBehindAsync(foldersBefore, ct);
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
}
