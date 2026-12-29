using System.Diagnostics;

namespace MicroVM.VmTests;

/// <summary>ProcessStartException: when a command can't be started, and that nothing else looks like it.</summary>
[Trait("Category", "Vm")]
public class StartFailureTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    private const UnixFileMode Executable = (UnixFileMode)0x1ED; // 0755

    private LinuxVm Vm => fixture.Vm;

    private static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData("no-such-command", 127, "command not found")]
    [InlineData("/no/such/file", 127, "no such file or directory")]
    [InlineData("/etc/passwd", 126, "permission denied")]
    [InlineData("/etc", 126, "permission denied")]
    public async Task TheMessageSaysWhy(string command, int exitCode, string reason)
    {
        ProcessStartException e = await FailAsync([command]);
        Assert.Equal($"Could not start {command}: {reason}.", e.Message);
        Assert.Equal(exitCode, e.ExitCode);
    }

    [Fact]
    public async Task ABadUserOrDirectoryIsNamed()
    {
        ProcessStartException user = await FailAsync(["id"], new ExecOptions { User = "bob" });
        Assert.Equal(
            "Could not start id: user 'bob' is not in the image's /etc/passwd.",
            user.Message
        );
        Assert.Equal(125, user.ExitCode);

        ProcessStartException folder = await FailAsync(
            ["id"],
            new ExecOptions { WorkingDirectory = "/nope" }
        );
        Assert.Contains("working directory /nope: ", folder.Message, StringComparison.Ordinal);
        Assert.Equal(125, folder.ExitCode);
    }

    [Theory]
    [InlineData("#!/bin/bash\n", 127, "it needs /bin/bash, which isn't in the image")]
    [InlineData("#!/bin/sh\r\n", 127, "it has Windows line endings (CR LF)")]
    [InlineData("\x01\x02", 126, "it is neither a program for this CPU nor a script")]
    public async Task AFileThatCannotRunSaysWhatIsWrong(string content, int exitCode, string reason)
    {
        string path = "/usr/local/bin/" + Guid.NewGuid().ToString("N");
        await WriteProgramAsync(path, Encoding.UTF8.GetBytes(content));
        ProcessStartException e = await FailAsync([path]);
        Assert.StartsWith($"Could not start {path}: {reason}", e.Message);
        Assert.Equal(exitCode, e.ExitCode);

        // The same through PATH, where the message names the file that was found.
        string name = Path.GetFileName(path);
        e = await FailAsync([name]);
        Assert.StartsWith($"Could not start {name}: {path} {reason[3..]}", e.Message);
        Assert.Equal(exitCode, e.ExitCode);
    }

    /// <summary>As when a program built for glibc runs on alpine.</summary>
    [Fact]
    public async Task AProgramForAnotherCLibraryNamesTheMissingLoader()
    {
        byte[] busybox = await Vm.ReadFileAsync("/bin/busybox", Timeout());
        int at = busybox.AsSpan().IndexOf("ld-musl"u8);
        Assert.True(at > 0);
        "ld-nope"u8.CopyTo(busybox.AsSpan(at));
        await WriteProgramAsync("/tmp/nope", busybox);
        ProcessStartException e = await FailAsync(["/tmp/nope"]);
        Assert.Matches(
            @"^Could not start /tmp/nope: it needs /lib/ld-nope-\S+\.so\.1, which isn't in the image\.$",
            e.Message
        );
    }

    /// <summary>The kernel's error is the same when the interpreter exists but can't run either.</summary>
    [Fact]
    public async Task AnInterpreterThatCannotRunIsNotCalledMissing()
    {
        byte[] busybox = await Vm.ReadFileAsync("/bin/busybox", Timeout());
        "ld-nope"u8.CopyTo(busybox.AsSpan(busybox.AsSpan().IndexOf("ld-musl"u8)));
        await WriteProgramAsync("/opt/python3", busybox);
        await WriteProgramAsync("/opt/run.py", "#!/opt/python3\n"u8.ToArray());
        ProcessStartException e = await FailAsync(["/opt/run.py"]);
        Assert.Matches(
            @"^Could not start /opt/run\.py: it needs /opt/python3, which needs /lib/ld-nope-\S+, which isn't in the image\.$",
            e.Message
        );
        Assert.Equal(127, e.ExitCode);

        await WriteProgramAsync("/opt/other-cpu", [1, 2]);
        await WriteProgramAsync("/opt/script", "#!/opt/other-cpu\n"u8.ToArray());
        e = await FailAsync(["/opt/script"]);
        Assert.StartsWith(
            "Could not start /opt/script: it needs /opt/other-cpu, which is neither a program for this CPU",
            e.Message
        );
        Assert.Equal(126, e.ExitCode);
    }

    /// <summary>As the kernel does when memory runs out. Here the launcher waits for /etc/passwd meanwhile.</summary>
    [Fact]
    public async Task ALauncherThatIsKilledIsNotACommandThatRan()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", StartMainProcess = false },
            ct
        );
        const string Kill =
            "mv /etc/passwd /etc/p; mkfifo /etc/passwd; echo ready; until pkill -9 -x launcher; do sleep 0.01; done; "
            + "rm /etc/passwd; mv /etc/p /etc/passwd";
        await using IVmProcess killer = await vm.StartProcessAsync(["sh", "-c", Kill], ct);
        using StreamReader output = new(killer.StandardOutput);
        Assert.Equal("ready", await output.ReadLineAsync(ct));

        ProcessStartException e = await Assert.ThrowsAsync<ProcessStartException>(() =>
            vm.ExecAsync(["true"], ct)
        );
        Assert.Equal("Could not start true: the launcher ended with exit code 137.", e.Message);
        Assert.Equal(125, e.ExitCode);
        await killer.WaitForExitAsync(ct);
        Assert.Equal(new ExecResult(0, "ok\n", ""), await vm.ExecAsync(["echo", "ok"], ct));
    }

    /// <summary>
    /// A cancelled start must not get at the pipe of another one. Each is followed by a start that must succeed, which also
    /// keeps the guest from falling behind: openvmm refuses more than 1024 connections.
    /// </summary>
    [Fact]
    public async Task CancelledStartsDoNotDisturbOthers()
    {
        CancellationToken ct = Timeout();
        Stopwatch watch = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 24).Select(StartUntilTimeIsUpAsync));

        async Task StartUntilTimeIsUpAsync(int n)
        {
            Random random = new(n);
            while (watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                using CancellationTokenSource soon =
                    CancellationTokenSource.CreateLinkedTokenSource(ct);
                soon.CancelAfter(TimeSpan.FromMicroseconds(random.Next(200, 6000)));
                try
                {
                    Assert.Equal(
                        new ExecResult(0, "", ""),
                        await Vm.ExecAsync(["true"], soon.Token)
                    );
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

                ExecResult r = await Vm.ExecAsync(["echo", "ok"], ct);
                Assert.Equal(new ExecResult(0, "ok\n", ""), r);
            }
        }
    }

    /// <summary>As a shell does: a file it can't run doesn't end the search.</summary>
    [Fact]
    public async Task ThePathSearchGoesOnAfterAFileThatCannotRun()
    {
        await Vm.WriteFileAsync(
            "/a/tool",
            "#!/bin/sh\necho a"u8.ToArray(),
            cancellationToken: Timeout()
        ); // not executable
        await WriteProgramAsync("/b/tool", "#!/no/shell\n"u8.ToArray());
        await WriteProgramAsync("/c/tool", "#!/bin/sh\necho c"u8.ToArray());
        ExecOptions options = new() { Environment = { ["PATH"] = "/a:/b:/c" } };
        Assert.Equal(
            new ExecResult(0, "c\n", ""),
            await Vm.ExecAsync(["tool"], options, Timeout())
        );

        ProcessStartException e = await FailAsync(
            ["tool"],
            options with
            {
                Environment = new Dictionary<string, string> { ["PATH"] = "/a:/b" },
            }
        );
        Assert.Equal(126, e.ExitCode);
    }

    [Fact]
    public async Task TheProgramsOwnExitCodesAreResults()
    {
        foreach (int code in new[] { 125, 126, 127 })
        {
            ExecResult r = await Vm.ExecAsync(["sh", "-c", $"exit {code}"], Timeout());
            Assert.Equal(new ExecResult(code, "", ""), r);
        }
        ExecResult shells = await Vm.ExecAsync(["sh", "-c", "no-such-command"], Timeout());
        Assert.Equal(127, shells.ExitCode);
    }

    [Fact]
    public async Task ACommandWithATerminalFailsTheSame()
    {
        ProcessStartException e = await FailAsync(
            ["no-such-command"],
            new ExecOptions { Terminal = new TerminalSize(80, 24) }
        );
        Assert.Equal("Could not start no-such-command: command not found.", e.Message);
    }

    /// <summary>Each start has a pipe of its own, which the others must not hold open.</summary>
    [Fact]
    public async Task ManyStartsAtOnceEachGetTheirOwnResult()
    {
        CancellationToken ct = Timeout();
        await Task.WhenAll(
            Enumerable
                .Range(0, 200)
                .Select(async i =>
                {
                    if (i % 2 == 0)
                        await Assert.ThrowsAsync<ProcessStartException>(() =>
                            Vm.ExecAsync([$"no-{i}"], ct)
                        );
                    else
                        Assert.Equal(
                            new ExecResult(0, $"{i}\n", ""),
                            await Vm.ExecAsync(["echo", $"{i}"], ct)
                        );
                })
        );
    }

    /// <summary>Failed, finished and abandoned starts: the agent closes its end of every pipe.</summary>
    [Fact]
    public async Task StartsLeaveNoFilesOpenInTheAgent()
    {
        CancellationToken ct = Timeout();
        int before = await CountAgentFilesAsync(ct);
        for (int i = 0; i < 50; i++)
        {
            await Assert.ThrowsAsync<ProcessStartException>(() => Vm.ExecAsync(["nope"], ct));
            await Vm.ExecAsync(["true"], ct);
            using CancellationTokenSource soon = CancellationTokenSource.CreateLinkedTokenSource(
                ct
            );
            soon.CancelAfter(TimeSpan.FromMicroseconds(i * 50)); // up to 2.5 ms: some before the command runs
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Vm.ExecAsync(["sleep", "1000"], soon.Token)
            );
        }
        int after = int.MaxValue;
        while (after > before + 5) // calls that were cancelled last may still be ending
        {
            await Task.Delay(100, ct);
            after = await CountAgentFilesAsync(ct);
        }
        ExecResult left = await Vm.ExecAsync(
            [
                "sh",
                "-c",
                "pgrep -x launcher; pgrep -f '^sleep 1000'; pgrep -f '^/init --helper' | wc -l",
            ],
            ct
        );
        Assert.InRange(int.Parse(left.StandardOutput, CultureInfo.InvariantCulture), 0, 4); // only those that wait
    }

    /// <summary>As the kernel does when memory runs out. A call takes the next one, or starts its own.</summary>
    [Fact]
    public async Task HelpersKilledWhileTheyWaitAreReplaced()
    {
        CancellationToken ct = Timeout();
        byte[] content = [1];
        for (int i = 0; i < 10; i++)
        {
            await Vm.WriteFileAsync("/tmp/file", content, cancellationToken: ct); // so one for files waits too
            await Vm.ExecAsync(["pkill", "-9", "-f", "^/init --helper"], ct);
            Assert.Equal(new ExecResult(0, "ok\n", ""), await Vm.ExecAsync(["echo", "ok"], ct));
            Assert.Equal(content, await Vm.ReadFileAsync("/tmp/file", ct));
        }
    }

    private async Task<int> CountAgentFilesAsync(CancellationToken ct)
    {
        ExecResult r = await Vm.ExecAsync(["sh", "-c", "ls /proc/1/fd | wc -l"], ct);
        return int.Parse(r.StandardOutput, CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task AMainProcessThatCannotStartFailsTheStart()
    {
        VmTest.RequireHypervisor();
        ProcessStartException e = await Assert.ThrowsAsync<ProcessStartException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "alpine", Command = ["my-servr", "--port", "80"] },
                Timeout(180)
            )
        );
        Assert.Equal("Could not start my-servr: command not found.", e.Message);
        Assert.Equal(127, e.ExitCode);
    }

    private Task<ProcessStartException> FailAsync(string[] command, ExecOptions? options = null) =>
        Assert.ThrowsAsync<ProcessStartException>(() =>
            Vm.StartProcessAsync(command, options, Timeout())
        );

    private Task WriteProgramAsync(string path, byte[] content) =>
        Vm.WriteFileAsync(path, content, new GuestFileOptions { Mode = Executable }, Timeout());
}
