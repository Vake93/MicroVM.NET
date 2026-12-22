namespace MicroVM.VmTests;

/// <summary>One alpine VM, no main process, shared by the exec tests.</summary>
public sealed class AlpineVmFixture : IAsyncLifetime
{
    public LinuxVm? Vm { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (!LinuxVm.GetCapabilities().CanRun)
            return; // each test skips with the reason
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        Vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                MemoryMb = 512,
            },
            cts.Token
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (Vm is not null)
            await Vm.DisposeAsync();
    }
}

/// <summary>M2: exec, streaming, concurrency, cancellation, users and signals (SPEC section 13).</summary>
[Trait("Category", "Vm")]
public class ExecTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    LinuxVm Vm
    {
        get
        {
            VmTest.RequireHypervisor();
            return fixture.Vm
                ?? throw new InvalidOperationException("The shared VM did not start.");
        }
    }

    static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task ExecReturnsExitCodeAndBothStreamsExactly()
    {
        ExecResult r = await Vm.ExecAsync(
            ["sh", "-c", "echo out; echo err >&2; exit 3"],
            Timeout()
        );
        Assert.Equal(new ExecResult(3, "out\n", "err\n"), r);
    }

    [Fact]
    public async Task HundredMegabytesThroughStdinAndBackWithBoundedMemory()
    {
        const long total = 100L * 1024 * 1024;
        LinuxVm vm = Vm;
        CancellationToken ct = Timeout(180);
        await using VmProcess cat = await vm.StartProcessAsync(
            new ExecOptions { Command = ["cat"] },
            ct
        );

        long before = GC.GetTotalMemory(forceFullCollection: true);
        long peak = before;
        using CancellationTokenSource sampling = new();
        Task sampler = Task.Run(
            async () =>
            {
                while (!sampling.IsCancellationRequested)
                {
                    peak = Math.Max(peak, GC.GetTotalMemory(false));
                    try
                    {
                        await Task.Delay(20, sampling.Token);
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
            $"100 MB round trip in {sw.Elapsed.TotalSeconds:F1} s; host managed heap growth {hostGrowthMb:F1} MB; agent VmHWM {hwmKb / 1024.0:F1} MB"
        );
        Assert.True(
            hostGrowthMb < 48,
            $"Host managed heap grew by {hostGrowthMb:F1} MB during the transfer."
        );
        Assert.True(hwmKb < 96 * 1024, $"The agent's peak RSS was {hwmKb / 1024.0:F1} MB.");
    }

    [Fact]
    public async Task FiftyConcurrentExecsSucceed()
    {
        LinuxVm vm = Vm;
        CancellationToken ct = Timeout(120);
        ExecResult[] results = await Task.WhenAll(
            Enumerable
                .Range(0, 50)
                .Select(i =>
                    vm.ExecAsync(
                        ["sh", "-c", $"sleep 0.2; echo {i}; echo e{i} >&2; exit {i % 7}"],
                        ct
                    )
                )
        );
        for (int i = 0; i < 50; i++)
            Assert.Equal(new ExecResult(i % 7, $"{i}\n", $"e{i}\n"), results[i]);
    }

    [Fact]
    public async Task CancellationKillsTheWholeProcessGroup()
    {
        LinuxVm vm = Vm;
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        cts.CancelAfter(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            vm.ExecAsync(["sh", "-c", "sleep 1234 & sleep 1235; echo not-reached"], cts.Token)
        );

        // The agent kills the group when the call is cancelled; give it a moment, then nothing may be left.
        Stopwatch deadline = Stopwatch.StartNew();
        string left;
        do
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            left = string.Join(
                '\n',
                (await vm.ExecAsync(["ps", "-o", "pid,args"], Timeout()))
                    .StdOut.Split('\n')
                    .Where(l => l.Contains("sleep 123", StringComparison.Ordinal))
            );
        } while (left.Length > 0 && deadline.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(left.Length == 0, "Guest processes survived cancellation:\n" + left);
    }

    [Fact]
    public async Task DisposingARunningProcessKillsIt()
    {
        LinuxVm vm = Vm;
        VmProcess p = await vm.StartProcessAsync(
            new ExecOptions { Command = ["sleep", "4321"] },
            Timeout()
        );
        await p.DisposeAsync();
        await AssertNoProcessAsync(vm, "sleep 4321");
    }

    [Fact]
    public async Task OrphanedProcessesAreReaped()
    {
        LinuxVm vm = Vm;
        // sh exits at once; the two sleeps are orphaned and reparented to the agent (PID 1).
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", "sleep 0.3 & sleep 0.3 & echo started"],
            Timeout()
        );
        Assert.Equal(0, r.ExitCode);
        await Task.Delay(1500, TestContext.Current.CancellationToken);

        ExecResult stat = await vm.ExecAsync(
            ["sh", "-c", "cat /proc/[0-9]*/stat 2>/dev/null"],
            Timeout()
        );
        List<string> zombies =
        [
            .. stat
                .StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l =>
                    l.LastIndexOf(')') is var close and > 0
                    && l.Length > close + 2
                    && l[close + 2] == 'Z'
                ),
        ];
        Assert.True(zombies.Count == 0, "Zombie processes:\n" + string.Join('\n', zombies));
        await AssertNoProcessAsync(vm, "sleep 0.3");
    }

    [Fact]
    public async Task NamedNonRootUserGetsUidGidAndSupplementaryGroups()
    {
        LinuxVm vm = Vm;
        ExecResult setup = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "id alice >/dev/null 2>&1 || { addgroup -g 2000 devs && addgroup -g 2001 ops && adduser -D -u 1234 alice && addgroup alice devs && addgroup alice ops; }",
            ],
            Timeout()
        );
        Assert.True(setup.ExitCode == 0, setup.StdErr);

        ExecResult id = await vm.ExecAsync(
            new ExecOptions { Command = ["id"], User = "alice" },
            Timeout()
        );
        Assert.Equal(
            new ExecResult(
                0,
                "uid=1234(alice) gid=1234(alice) groups=1234(alice),2000(devs),2001(ops)\n",
                ""
            ),
            id
        );

        ExecResult env = await vm.ExecAsync(
            new ExecOptions
            {
                Command = ["sh", "-c", "echo $HOME; id -u; cat /proc/self/status | grep ^Groups"],
                User = "alice",
            },
            Timeout()
        );
        Assert.Equal("/home/alice\n1234\nGroups:\t1234 2000 2001 \n", env.StdOut);

        ExecResult numeric = await vm.ExecAsync(
            new ExecOptions { Command = ["id"], User = "4000:4001" },
            Timeout()
        );
        Assert.Equal("uid=4000 gid=4001 groups=4001\n", numeric.StdOut);

        ExecResult unknown = await vm.ExecAsync(
            new ExecOptions { Command = ["id"], User = "nobody-here" },
            Timeout()
        );
        Assert.Equal(125, unknown.ExitCode);
        Assert.Contains("not in the image's /etc/passwd", unknown.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SigpipeIsResetSoPipelinesEndNormally()
    {
        LinuxVm vm = Vm;
        ExecResult r = await vm.ExecAsync(["sh", "-c", "yes | head -1"], Timeout(15));
        Assert.Equal(new ExecResult(0, "y\n", ""), r);

        ExecResult mask = await vm.ExecAsync(
            ["sh", "-c", "grep -E '^Sig(Ign|Blk)' /proc/self/status"],
            Timeout()
        );
        Assert.Equal("SigBlk:\t0000000000000000\nSigIgn:\t0000000000000000\n", mask.StdOut);
    }

    [Fact]
    public async Task NotFoundIs127AndNotExecutableIs126()
    {
        LinuxVm vm = Vm;
        ExecResult missing = await vm.ExecAsync(["no-such-command"], Timeout());
        Assert.Equal(127, missing.ExitCode);
        Assert.Contains(
            "no-such-command: command not found",
            missing.StdErr,
            StringComparison.Ordinal
        );

        ExecResult notExec = await vm.ExecAsync(["/etc/passwd"], Timeout());
        Assert.Equal(126, notExec.ExitCode);

        ExecResult badCwd = await vm.ExecAsync(
            new ExecOptions { Command = ["pwd"], WorkingDirectory = "/does/not/exist" },
            Timeout()
        );
        Assert.Equal(125, badCwd.ExitCode);
    }

    [Fact]
    public async Task EnvironmentAndWorkingDirectoryReachTheProcess()
    {
        ExecResult r = await Vm.ExecAsync(
            new ExecOptions
            {
                Command = ["sh", "-c", "echo \"$GREETING\" \"$PATH\"; pwd"],
                Environment = { ["GREETING"] = "hello world" },
                WorkingDirectory = "/tmp",
            },
            Timeout()
        );
        Assert.Equal(
            "hello world /usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin\n/tmp\n",
            r.StdOut
        );
    }

    [Fact]
    public async Task SignalsReachTheProcessGroup()
    {
        LinuxVm vm = Vm;
        await using VmProcess p = await vm.StartProcessAsync(
            new ExecOptions
            {
                Command =
                [
                    "sh",
                    "-c",
                    "trap 'echo got-usr1; exit 5' USR1; echo ready; while :; do sleep 0.05; done",
                ],
            },
            Timeout()
        );
        StreamReader reader = new(p.StandardOutput);
        Assert.Equal("ready", await reader.ReadLineAsync(Timeout()));
        await p.SignalAsync(
            10 /* SIGUSR1 */
            ,
            Timeout()
        );
        Assert.Equal("got-usr1", await reader.ReadLineAsync(Timeout()));
        Assert.Equal(5, await p.WaitForExitAsync(Timeout()));
    }

    [Fact]
    public async Task OutputOverTheCapFailsInsteadOfBuffering()
    {
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            Vm.ExecAsync(["head", "-c", "17000000", "/dev/zero"], Timeout(120))
        );
        Assert.Contains("StartProcessAsync", e.Message, StringComparison.Ordinal);
    }

    static async Task AssertNoProcessAsync(LinuxVm vm, string args)
    {
        Stopwatch deadline = Stopwatch.StartNew();
        string left;
        do
        {
            left = string.Join(
                '\n',
                (await vm.ExecAsync(["ps", "-o", "pid,stat,args"], Timeout()))
                    .StdOut.Split('\n')
                    .Where(l => l.Contains(args, StringComparison.Ordinal))
            );
            if (left.Length == 0)
                return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Fail($"'{args}' is still running:\n{left}");
    }
}
