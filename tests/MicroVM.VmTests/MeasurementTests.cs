namespace MicroVM.VmTests;

/// <summary>These tests measure the whole test process (heap, handles, temp files), so they must run alone.</summary>
[CollectionDefinition(nameof(Solo), DisableParallelization = true)]
public sealed class Solo;

[Trait("Category", "Vm")]
[Collection(nameof(Solo))]
public class MeasurementTests
{
    private const int MB = 1024 * 1024;
    private static readonly LinuxVmOptions s_alpine = new() { Image = "alpine", Command = [] };

    [Fact]
    public async Task HundredMegabytesThroughStdinAndBackWithBoundedMemory()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        await using LinuxVm vm = await LinuxVm.StartAsync(s_alpine, ct);
        await using VmProcess cat = await vm.StartProcessAsync(
            new ExecOptions { Command = ["cat"] },
            ct
        );

        await using HeapSampler heap = new();
        Stopwatch sw = Stopwatch.StartNew();
        Task<byte[]> sending = Task.Run(
            () => SendRandomBytesAsync(cat.StandardInput, 100 * MB, ct),
            ct
        );
        (long received, byte[] receivedHash) = await ReadToEndAsync(cat.StandardOutput, ct);
        byte[] sentHash = await sending;
        int exitCode = await cat.WaitForExitAsync(ct);
        sw.Stop();

        double hostGrowthMb = (double)await heap.StopAsync() / MB;
        double agentPeakMb = await AgentPeakMemoryMbAsync(vm, ct);
        Report(
            $"100 MB round trip in {sw.Elapsed.TotalSeconds:F1} s; host live heap growth {hostGrowthMb:F1} MB; agent peak {agentPeakMb:F1} MB"
        );

        Assert.Equal(0, exitCode);
        Assert.Equal(100 * MB, received);
        Assert.Equal(sentHash, receivedHash);
        Assert.True(hostGrowthMb < 48, $"The host's live heap grew by {hostGrowthMb:F1} MB.");
        Assert.True(agentPeakMb < 96, $"The agent's peak memory was {agentPeakMb:F1} MB.");
    }

    [Fact]
    public async Task HundredStartStopCyclesLeakNothing()
    {
        VmTest.RequireHypervisor();
        const int cycles = 100;
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(20));

        // Warm up once, so caches, the thread pool and lazily loaded code don't count as leaks.
        await RunOneVmAsync(stopFirst: false, ct);
        int handlesBefore = CountOpenHandles();
        HashSet<string> foldersBefore = RunFolders.Snapshot();
        using PrivateTemp temp = new();

        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < cycles; i++)
            await RunOneVmAsync(stopFirst: i % 2 == 0, ct);
        sw.Stop();

        await Task.Delay(1000, ct); // the last VM's handles may take a moment to close
        int handlesAfter = CountOpenHandles();
        Report(
            $"{cycles} cycles in {sw.Elapsed.TotalSeconds:F0} s ({sw.Elapsed.TotalMilliseconds / cycles:F0} ms each); handles {handlesBefore} -> {handlesAfter}"
        );

        await HostDriver.AssertNoOwnOpenVmmAsync(ct);
        await RunFolders.AssertNoneLeftBehindAsync(foldersBefore, ct);
        temp.AssertEmpty();
        Assert.True(
            handlesAfter - handlesBefore < 50,
            $"Open handles grew from {handlesBefore} to {handlesAfter} over {cycles} cycles."
        );
    }

    /// <summary>Starts a VM, runs a command in it, and ends it with StopAsync or by disposing it only.</summary>
    private static async Task RunOneVmAsync(bool stopFirst, CancellationToken ct)
    {
        await using LinuxVm vm = await LinuxVm.StartAsync(s_alpine, ct);
        ExecResult result = await vm.ExecAsync(["echo", "hello"], ct);
        Assert.Equal("hello\n", result.StdOut);
        if (stopFirst)
            await vm.StopAsync(ct: ct);
    }

    /// <summary>Writes random bytes, closes the stream and returns the SHA-256 of what it wrote.</summary>
    private static async Task<byte[]> SendRandomBytesAsync(
        Stream stream,
        long count,
        CancellationToken ct
    )
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Random random = new(42);
        byte[] chunk = new byte[MB / 4];
        for (long sent = 0; sent < count; sent += chunk.Length)
        {
            random.NextBytes(chunk);
            hash.AppendData(chunk);
            await stream.WriteAsync(chunk, ct);
        }
        await stream.DisposeAsync();
        return hash.GetHashAndReset();
    }

    /// <summary>Reads to the end, keeping only the length and the SHA-256.</summary>
    private static async Task<(long Length, byte[] Hash)> ReadToEndAsync(
        Stream stream,
        CancellationToken ct
    )
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[MB / 8];
        long length = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            length += read;
        }
        return (length, hash.GetHashAndReset());
    }

    /// <summary>The agent is PID 1; VmHWM is the most memory it has held, in kB.</summary>
    private static async Task<double> AgentPeakMemoryMbAsync(LinuxVm vm, CancellationToken ct)
    {
        ExecResult result = await vm.ExecAsync(
            ["awk", "/^VmHWM:/ { print $2 }", "/proc/1/status"],
            ct
        );
        return long.Parse(result.StdOut, CultureInfo.InvariantCulture) / 1024.0;
    }

    private static int CountOpenHandles()
    {
        // Handles of objects nobody uses any more aren't leaks: finalizers close them.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using Process self = Process.GetCurrentProcess();
        return self.HandleCount;
    }

    private static void Report(string line) =>
        TestContext.Current.TestOutputHelper?.WriteLine(line);
}
