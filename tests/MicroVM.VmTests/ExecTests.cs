namespace MicroVM.VmTests;

/// <summary>Exec, streaming, concurrency, cancellation, users and signals (SPEC section 13).</summary>
[Trait("Category", "Vm")]
public class ExecTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    LinuxVm Vm => fixture.Vm;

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

    [Theory]
    [InlineData("")]
    [InlineData("nobody")]
    public async Task StandardStreamsOpenByPath(string user)
    {
        await using VmProcess p = await Vm.StartProcessAsync(
            new ExecOptions
            {
                Command =
                [
                    "sh",
                    "-c",
                    "cat /dev/stdin > /dev/stdout; echo err > /dev/stderr; echo fd > /dev/fd/1",
                ],
                User = user,
            },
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
            new ExecOptions
            {
                Command = ["sh", "-c", Script.ReplaceLineEndings("\n")],
                User = "nobody",
            },
            Timeout()
        );
        Assert.True(r.ExitCode == 0, r.ToString());
        Assert.Equal("hello\n", r.StdOut);
    }

    /// <summary>Servers such as redis and haproxy raise their own limit, and refuse work or don't start if they can't.</summary>
    [Fact]
    public async Task ANonRootUserCanRaiseTheOpenFileLimit()
    {
        ExecResult r = await Vm.ExecAsync(
            new ExecOptions
            {
                Command = ["sh", "-c", "ulimit -Sn; ulimit -Hn; ulimit -Sn 65536 && ulimit -Sn"],
                User = "nobody",
            },
            Timeout()
        );
        Assert.Equal(new ExecResult(0, "1024\n524288\n65536\n", ""), r);
    }

    /// <summary>With 1024 it failed calls from about 275 at a time.</summary>
    [Fact]
    public async Task TheAgentItselfMayOpenManyFiles()
    {
        ExecResult r = await Vm.ExecAsync(["grep", "open files", "/proc/1/limits"], Timeout());
        Assert.Matches(@"^Max open files\s+524288\s+524288\s+files\s*$", r.StdOut);
    }

    [Fact]
    public async Task ANonRootUserCanPing()
    {
        ExecResult r = await Vm.ExecAsync(
            new ExecOptions
            {
                Command = ["ping", "-c", "1", "-W", "5", "127.0.0.1"],
                User = "nobody",
            },
            Timeout()
        );
        Assert.True(r.ExitCode == 0, r.ToString());
    }

    [Fact]
    public async Task ATerminalOpensByPathForAnotherUser()
    {
        await using VmProcess p = await Vm.StartProcessAsync(
            new ExecOptions
            {
                Command = ["sh", "-c", "echo out > /dev/stdout; echo tty > $(tty)"],
                User = "nobody",
                Terminal = new TerminalSize(80, 24),
            },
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
        VmProcess p = await vm.StartProcessAsync(
            new ExecOptions { Command = ["sleep", "4321"] },
            Timeout()
        );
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
                .StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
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
        const int sigusr1 = 10;
        await p.SignalAsync(sigusr1, Timeout());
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

    /// <summary>Its own VM: a failure here ends the VM, which would fail the tests that share one.</summary>
    [Fact]
    public async Task ClosingCommandsWhileTheyWriteKeepsTheVmRunning()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(120);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", Command = [] },
            ct
        );
        byte[] buffer = new byte[4096];
        for (int i = 0; i < 500; i++)
        {
            await using VmProcess p = await vm.StartProcessAsync(
                new ExecOptions { Command = ["cat", "/dev/zero"] },
                ct
            );
            await p.StandardOutput.ReadExactlyAsync(buffer, ct);
        }
        Assert.Equal(new ExecResult(0, "ok\n", ""), await vm.ExecAsync(["echo", "ok"], ct));
    }
}
