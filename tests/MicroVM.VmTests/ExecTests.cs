namespace MicroVM.VmTests;

/// <summary>Exec, streaming, concurrency, cancellation, users and signals (SPEC section 13).</summary>
[Trait("Category", "Vm")]
public class ExecTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    private LinuxVm Vm => fixture.Vm;

    private static CancellationToken Timeout(int seconds = 60) =>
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

    [Theory]
    [InlineData("")]
    [InlineData("nobody")]
    public async Task StandardStreamsOpenByPath(string user)
    {
        await using IVmProcess p = await Vm.StartProcessAsync(
            [
                "sh",
                "-c",
                "cat /dev/stdin > /dev/stdout; echo err > /dev/stderr; echo fd > /dev/fd/1",
            ],
            new ExecOptions { User = user },
            Timeout()
        );
        using StreamReader stdout = new(p.StandardOutput);
        using StreamReader stderr = new(p.StandardError);
        await p.StandardInput.WriteAsync("in\n"u8.ToArray(), Timeout());
        await p.StandardInput.DisposeAsync();
        Task<string> err = stderr.ReadToEndAsync(Timeout());
        Assert.Equal("in\nfd\n", await stdout.ReadToEndAsync(Timeout()));
        Assert.Equal("err\n", await err);
        Assert.Equal(0, await p.WaitForExitAsync(Timeout()));
    }

    /// <summary>As in Docker: images such as haproxy run a server on port 80 as a user of their own.</summary>
    [Fact]
    public async Task ANonRootUserCanListenOnALowPort()
    {
        const string Script = """
            echo hello | nc -l -p 80 &
            for i in $(seq 50); do
              nc 127.0.0.1 80 < /dev/null && exit 0
              sleep 0.1
            done
            exit 1
            """;
        ExecResult r = await Vm.ExecAsync(
            ["sh", "-c", Script.ReplaceLineEndings("\n")],
            new ExecOptions { User = "nobody" },
            Timeout()
        );
        Assert.True(r.ExitCode == 0, r.ToString());
        Assert.Equal("hello\n", r.StandardOutput);
    }

    /// <summary>Servers such as redis and haproxy raise their own limit, and refuse work or don't start if they can't.</summary>
    [Fact]
    public async Task ANonRootUserCanRaiseTheOpenFileLimit()
    {
        ExecResult r = await Vm.ExecAsync(
            ["sh", "-c", "ulimit -Sn; ulimit -Hn; ulimit -Sn 65536 && ulimit -Sn"],
            new ExecOptions { User = "nobody" },
            Timeout()
        );
        Assert.Equal(new ExecResult(0, "1024\n524288\n65536\n", ""), r);
    }

    /// <summary>With 1024 it failed calls from about 275 at a time.</summary>
    [Fact]
    public async Task TheAgentItselfMayOpenManyFiles()
    {
        ExecResult r = await Vm.ExecAsync(["grep", "open files", "/proc/1/limits"], Timeout());
        Assert.Matches(@"^Max open files\s+524288\s+524288\s+files\s*$", r.StandardOutput);
    }

    [Fact]
    public async Task ANonRootUserCanPing()
    {
        ExecResult r = await Vm.ExecAsync(
            ["ping", "-c", "1", "-W", "5", "127.0.0.1"],
            new ExecOptions { User = "nobody" },
            Timeout()
        );
        Assert.True(r.ExitCode == 0, r.ToString());
    }

    [Fact]
    public async Task ATerminalOpensByPathForAnotherUser()
    {
        await using IVmProcess p = await Vm.StartProcessAsync(
            ["sh", "-c", "echo out > /dev/stdout; echo tty > $(tty)"],
            new ExecOptions { User = "nobody", Terminal = new TerminalSize(80, 24) },
            Timeout()
        );
        using StreamReader screen = new(p.StandardOutput);
        Assert.Equal("out\r\ntty\r\n", await screen.ReadToEndAsync(Timeout()));
        Assert.Equal(0, await p.WaitForExitAsync(Timeout()));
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
        Task<ExecResult> exec = vm.ExecAsync(
            ["sh", "-c", "sleep 1234 & sleep 1235; echo not-reached"],
            cts.Token
        );
        await vm.WaitForProcessAsync("sleep 1234");
        await vm.WaitForProcessAsync("sleep 1235");
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exec);

        // The agent kills the group when the call is cancelled; give it a moment, then nothing may be left.
        await vm.AssertNoProcessAsync("sleep 123");
    }

    [Fact]
    public async Task DisposingARunningProcessKillsIt()
    {
        LinuxVm vm = Vm;
        IVmProcess p = await vm.StartProcessAsync(["sleep", "4321"], Timeout());
        await p.DisposeAsync();
        await vm.AssertNoProcessAsync("sleep 4321");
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
                .StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l =>
                    l.LastIndexOf(')') is var close and > 0
                    && l.Length > close + 2
                    && l[close + 2] == 'Z'
                ),
        ];
        Assert.True(zombies.Count == 0, "Zombie processes:\n" + string.Join('\n', zombies));
        await vm.AssertNoProcessAsync("sleep 0.3");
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
        Assert.True(setup.ExitCode == 0, setup.StandardError);

        ExecResult id = await vm.ExecAsync(["id"], new ExecOptions { User = "alice" }, Timeout());
        Assert.Equal(
            new ExecResult(
                0,
                "uid=1234(alice) gid=1234(alice) groups=1234(alice),2000(devs),2001(ops)\n",
                ""
            ),
            id
        );

        ExecResult env = await vm.ExecAsync(
            ["sh", "-c", "echo $HOME; id -u; cat /proc/self/status | grep ^Groups"],
            new ExecOptions { User = "alice" },
            Timeout()
        );
        Assert.Equal("/home/alice\n1234\nGroups:\t1234 2000 2001 \n", env.StandardOutput);

        ExecResult numeric = await vm.ExecAsync(
            ["id"],
            new ExecOptions { User = "4000:4001" },
            Timeout()
        );
        Assert.Equal("uid=4000 gid=4001 groups=4001\n", numeric.StandardOutput);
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
        Assert.Equal("SigBlk:\t0000000000000000\nSigIgn:\t0000000000000000\n", mask.StandardOutput);
    }

    [Fact]
    public async Task EnvironmentAndWorkingDirectoryReachTheProcess()
    {
        ExecResult r = await Vm.ExecAsync(
            ["sh", "-c", "echo \"$GREETING\" \"$PATH\"; pwd"],
            new ExecOptions
            {
                Environment = { ["GREETING"] = "hello world" },
                WorkingDirectory = "/tmp",
            },
            Timeout()
        );
        Assert.Equal(
            "hello world /usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin\n/tmp\n",
            r.StandardOutput
        );
    }

    [Fact]
    public async Task SignalsReachTheProcessGroup()
    {
        LinuxVm vm = Vm;
        await using IVmProcess p = await vm.StartProcessAsync(
            [
                "sh",
                "-c",
                "trap 'echo got-usr1; exit 5' USR1; echo ready; while :; do sleep 0.05; done",
            ],
            Timeout()
        );
        StreamReader reader = new(p.StandardOutput);
        Assert.Equal("ready", await reader.ReadLineAsync(Timeout()));
        const int sigusr1 = 10;
        await p.SignalAsync(sigusr1, Timeout());
        Assert.Equal("got-usr1", await reader.ReadLineAsync(Timeout()));
        Assert.Equal(5, await p.WaitForExitAsync(Timeout()));
    }

    /// <summary>Otherwise a command that reads its input would wait forever.</summary>
    [Fact]
    public async Task ExecGivesTheCommandNoInput()
    {
        CancellationToken ct = Timeout();
        ExecResult r = await Vm.ExecAsync(["cat"], ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(new ExecResult(0, "", ""), r);

        ExecOptions terminal = new() { Terminal = new TerminalSize(80, 24) };
        r = await Vm.ExecAsync(["cat"], terminal, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(0, r.ExitCode);
    }

    /// <summary>More than a pipe holds at once. Linux allows 128 KiB for each argument or variable.</summary>
    [Fact]
    public async Task ALargeCommandAndEnvironmentArriveWhole()
    {
        string big = new('x', 120_000);
        const string Script = "echo ${#BIG0} ${#BIG1} ${#BIG2} ${#BIG3} ${#1} ${#2} ${#3} ${#4}";
        ExecResult r = await Vm.ExecAsync(
            ["sh", "-c", Script, "sh", big, big, big, big],
            new ExecOptions
            {
                Environment =
                {
                    ["BIG0"] = big,
                    ["BIG1"] = big,
                    ["BIG2"] = big,
                    ["BIG3"] = big,
                },
            },
            Timeout()
        );
        string sizes = string.Join(' ', Enumerable.Repeat("120000", 8));
        Assert.Equal(new ExecResult(0, sizes + "\n", ""), r);
    }

    [Fact]
    public async Task OutputOverTheCapFailsInsteadOfBuffering()
    {
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            Vm.ExecAsync(["head", "-c", "17000000", "/dev/zero"], Timeout(120))
        );
        Assert.Contains("StartProcessAsync", e.Message, StringComparison.Ordinal);
    }

    /// <summary>Its own VM: a failure here ends the VM, which would fail the tests that share one.</summary>
    [Fact]
    public async Task ClosingCommandsWhileTheyWriteKeepsTheVmRunning()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(120);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", StartMainProcess = false },
            ct
        );
        byte[] buffer = new byte[4096];
        for (int i = 0; i < 500; i++)
        {
            await using IVmProcess p = await vm.StartProcessAsync(["cat", "/dev/zero"], ct);
            await p.StandardOutput.ReadExactlyAsync(buffer, ct);
        }
        Assert.Equal(new ExecResult(0, "ok\n", ""), await vm.ExecAsync(["echo", "ok"], ct));
    }
}
