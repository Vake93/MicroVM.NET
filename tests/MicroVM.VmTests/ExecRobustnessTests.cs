namespace MicroVM.VmTests;

/// <summary>Processes that don't read, hosts that don't read, and what other users in the guest can see or reach.</summary>
[Trait("Category", "Vm")]
public class ExecRobustnessTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    private LinuxVm Vm => fixture.Vm;

    private static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    /// <summary>Writes until the process, the window and the pipe hold all they can, so the next write waits.</summary>
    private static async Task FillStdinAsync(IVmProcess p, CancellationToken ct)
    {
        byte[] chunk = new byte[64 * 1024];
        for (int i = 0; i < 1000; i++)
        {
            using CancellationTokenSource stuck = CancellationTokenSource.CreateLinkedTokenSource(
                ct
            );
            stuck.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await p.StandardInput.WriteAsync(chunk, stuck.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return;
            }
        }
        Assert.Fail("Stdin never filled up.");
    }

    [Fact]
    public async Task AProcessThatDoesNotReadStdinCanBeSignalled()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions { Command = ["sleep", "7001"] },
            ct
        );
        await FillStdinAsync(p, ct);
        await p.SignalAsync(15, ct);
        Assert.Equal(143, await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
    }

    [Fact]
    public async Task AProcessThatDoesNotReadStdinIsKilledOnDispose()
    {
        CancellationToken ct = Timeout();
        IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions { Command = ["sleep", "7002"] },
            ct
        );
        await FillStdinAsync(p, ct);
        await p.StandardInput.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        await p.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        await Vm.AssertNoProcessAsync("sleep 7002");
    }

    /// <summary>The agent waits 2 s for a child that holds the output open; the call is closed within that time.</summary>
    [Fact]
    public async Task ChildrenOfAnExitedProcessAreKilledOnDispose()
    {
        CancellationToken ct = Timeout();
        IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions { Command = ["sh", "-c", "sleep 7004 & echo up"] },
            ct
        );
        Assert.Equal(3, await p.StandardOutput.ReadAtLeastAsync(new byte[3], 3, true, ct));
        await Vm.AssertNoProcessAsync("sh -c sleep 7004");
        await p.DisposeAsync();
        await Vm.AssertNoProcessAsync("sleep 7004");
    }

    /// <summary>A child left behind by a finished call gets an error when it writes, rather than hanging on a full pipe.</summary>
    [Fact]
    public async Task AChildLeftBehindCannotHangOnItsOutput()
    {
        CancellationToken ct = Timeout();
        ExecResult r = await Vm.ExecAsync(
            ["sh", "-c", "(sleep 3; yes; echo $? > /tmp/yes-ended) & exit 0"],
            ct
        );
        Assert.Equal(0, r.ExitCode);
        // Not polled: the calls would make the agent collect garbage, which closes a forgotten pipe too.
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        ExecResult ended = await Vm.ExecAsync(["cat", "/tmp/yes-ended"], ct);
        Assert.True(ended.ExitCode == 0, "The child still hangs.");
        Assert.NotEqual("0\n", ended.StandardOutput);
    }

    [Fact]
    public async Task FinishedCallsLeaveNoPipesOpenInTheAgent()
    {
        CancellationToken ct = Timeout();
        // Counted after every call: a garbage collection in the agent closes forgotten pipes, but only now and then.
        List<int> pipes = [];
        for (int i = 0; i < 20; i++)
        {
            ExecResult r = await Vm.ExecAsync(["sh", "-c", "ls -l /proc/1/fd | grep -c pipe:"], ct);
            pipes.Add(int.Parse(r.StandardOutput, CultureInfo.InvariantCulture));
        }
        Assert.True(
            pipes.Max() - pipes.Min() <= 6, // a call or two may still be closing
            $"Open pipes after each call: {string.Join(' ', pipes)}"
        );
    }

    /// <summary>More output than the buffers hold, read slowly: all of it must still arrive.</summary>
    [Fact]
    public async Task ASlowReaderGetsAllTheOutput()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions { Command = ["head", "-c", "5000000", "/dev/zero"] },
            ct
        );
        long total = 0;
        byte[] buffer = new byte[64 * 1024];
        int n;
        while ((n = await p.StandardOutput.ReadAsync(buffer, ct)) > 0)
        {
            total += n;
            await Task.Delay(60, ct); // about 5 s in all: longer than the agent waits for an idle output
        }
        Assert.Equal(5_000_000, total);
        Assert.Equal(0, await p.WaitForExitAsync(ct));
    }

    /// <summary>Its output is never quiet for long, and it would take hours to print as much as a pipe can hold.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChildThatKeepsPrintingDoesNotHoldBackTheExit(bool terminal)
    {
        CancellationToken ct = Timeout();
        ExecResult r = await Vm.ExecAsync(
                new ExecOptions
                {
                    // The end of a terminal's first process sends SIGHUP to the others.
                    Command =
                    [
                        "sh",
                        "-c",
                        "trap '' HUP; (while echo .; do sleep 0.05; done) & echo up; exit 3",
                    ],
                    Terminal = terminal ? new TerminalSize(80, 24) : null,
                },
                ct
            )
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(3, r.ExitCode);
        Assert.Contains("up", r.StandardOutput, StringComparison.Ordinal);
        Assert.Contains(".", r.StandardOutput, StringComparison.Ordinal);
    }

    /// <summary>The process's last output is still in its pipe when the agent stops waiting for the child.</summary>
    [Fact]
    public async Task ASlowReaderGetsAllTheOutputDespiteAPrintingChild()
    {
        const int Zeros = 5_000_000;
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions
            {
                Command =
                [
                    "sh",
                    "-c",
                    $"(while echo .; do sleep 0.05; done) & head -c {Zeros} /dev/zero; touch /tmp/zeros-written",
                ],
            },
            ct
        );
        byte[] buffer = new byte[64 * 1024];
        int zeros = 0;
        async Task<bool> ReadSomeAsync()
        {
            int n = await p.StandardOutput.ReadAsync(buffer, ct);
            zeros += buffer.AsSpan(0, n).Count((byte)0);
            return n > 0;
        }

        while ((await Vm.ExecAsync(["test", "-e", "/tmp/zeros-written"], ct)).ExitCode != 0)
            Assert.True(await ReadSomeAsync());
        Assert.True(zeros < Zeros, "Nothing was left to read.");
        await Task.Delay(TimeSpan.FromSeconds(3), ct); // longer than the agent waits for a child
        while (await ReadSomeAsync()) { }
        Assert.Equal(Zeros, zeros);
        Assert.Equal(0, await p.WaitForExitAsync(ct));
    }

    [Fact]
    public async Task ManySmallWritesNobodyReadsDoNotStallTheProcess()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions
            {
                Command = ["sh", "-c", "i=0; while [ $i -lt 3000 ]; do echo $i; i=$((i+1)); done"],
            },
            ct
        );
        Assert.Equal(0, await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct));
        using StreamReader reader = new(p.StandardOutput);
        string[] lines = (await reader.ReadToEndAsync(ct)).TrimEnd().Split('\n');
        Assert.Equal(3000, lines.Length);
        Assert.Equal("2999", lines[^1]);
    }

    [Fact]
    public async Task CancelledStartsLeaveNoProcess()
    {
        LinuxVm vm = Vm;
        CancellationToken ct = Timeout();
        for (int i = 0; i < 40; i++)
        {
            using CancellationTokenSource early = CancellationTokenSource.CreateLinkedTokenSource(
                ct
            );
            early.CancelAfter(TimeSpan.FromMilliseconds(i / 4.0));
            try
            {
                IVmProcess p = await vm.StartProcessAsync(
                    new ExecOptions { Command = ["sleep", "7003"] },
                    early.Token
                );
                await p.DisposeAsync();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        await vm.AssertNoProcessAsync("sleep 7003");
        Assert.Equal("ok\n", (await vm.ExecAsync(["echo", "ok"], ct)).StandardOutput);
    }

    /// <summary>A command line is readable for every user in the guest; an environment only for the process's own.</summary>
    [Fact]
    public async Task OtherUsersCannotSeeAProcessesEnvironment()
    {
        CancellationToken ct = Timeout();
        const string secret = "s3cret-7f1b";
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions
            {
                Command = ["sleep", "7005"],
                Environment = { ["PASSWORD"] = secret },
            },
            ct
        );
        // Watch while more processes launch: a launcher's command line must not carry the environment either.
        Task<ExecResult> watch = Vm.ExecAsync(
            new ExecOptions
            {
                Command =
                [
                    "sh",
                    "-c",
                    "i=0; while [ $i -lt 100 ]; do cat /proc/[0-9]*/cmdline /proc/[0-9]*/environ 2>/dev/null | tr '\\0' '\\n'; i=$((i+1)); done",
                ],
                User = "nobody",
            },
            ct
        );
        while (!watch.IsCompleted)
            await Vm.ExecAsync(
                new ExecOptions { Command = ["true"], Environment = { ["PASSWORD"] = secret } },
                ct
            );
        ExecResult seen = await watch;
        Assert.Contains("7005", seen.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, seen.StandardOutput, StringComparison.Ordinal);
    }

    /// <summary>The agent runs commands as root for whoever it accepts, so it must accept only the host.</summary>
    [Fact]
    public async Task GuestUsersCannotReachTheAgent()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(180);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "python:3-alpine",
                StartMainProcess = false,
                Network = null,
            },
            ct
        );
        const string script = """
            import fcntl, os, socket, struct
            own = 3
            try:
                with open("/dev/vsock", "rb") as f:
                    own = struct.unpack("I", fcntl.ioctl(f, 0x7B9, b"\0" * 4))[0]
            except OSError as e:
                print("own cid unknown:", e)
            for cid in (1, own):
                s = socket.socket(socket.AF_VSOCK, socket.SOCK_STREAM)
                s.settimeout(5)
                try:
                    s.connect((cid, 1024))
                    s.sendall(struct.pack("<IB", 1, 3))
                    print(cid, "REACHED" if s.recv(16) else "closed")
                except OSError as e:
                    print(cid, "refused:", e)
            """;
        ExecResult r = await vm.ExecAsync(
            new ExecOptions
            {
                Command = ["python3", "-c", script.ReplaceLineEndings("\n")],
                User = "nobody",
            },
            ct
        );
        TestContext.Current.TestOutputHelper?.WriteLine(r.ToString());
        Assert.True(r.ExitCode == 0, r.ToString());
        Assert.DoesNotContain("REACHED", r.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(0, (await vm.ExecAsync(["true"], ct)).ExitCode); // no shutdown got through
    }

    [Fact]
    public async Task TheGuestClockMatchesTheHost()
    {
        CancellationToken ct = Timeout();
        TimeSpan behind = TimeSpan.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            // Ends as a new second starts in the guest. The reply's way back only adds to the result, so take the least.
            ExecResult now = await Vm.ExecAsync(
                [
                    "sh",
                    "-c",
                    "s=$(date +%s); while [ $(date +%s) = $s ]; do :; done; echo $((s+1))",
                ],
                ct
            );
            TimeSpan off =
                DateTimeOffset.UtcNow
                - DateTimeOffset.FromUnixTimeSeconds(
                    long.Parse(now.StandardOutput.Trim(), CultureInfo.InvariantCulture)
                );
            if (off < behind)
                behind = off;
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"behind by at most {behind}");
        Assert.InRange(behind.TotalMilliseconds, -50, 200);
    }
}
