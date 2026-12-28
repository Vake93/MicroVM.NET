namespace MicroVM.VmTests;

/// <summary>ProcessStartException: when a command can't be started, and that nothing else looks like it.</summary>
[Trait("Category", "Vm")]
public class StartFailureTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    const UnixFileMode Executable = (UnixFileMode)0x1ED; // 0755

    LinuxVm Vm => fixture.Vm;

    static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData("no-such-command", 127, "command not found")]
    [InlineData("/no/such/file", 127, "no such file or directory")]
    [InlineData("/etc/passwd", 126, "permission denied")]
    [InlineData("/etc", 126, "permission denied")]
    public async Task TheMessageSaysWhy(string command, int exitCode, string reason)
    {
        ProcessStartException e = await FailAsync(new ExecOptions { Command = [command] });
        Assert.Equal($"Could not start {command}: {reason}.", e.Message);
        Assert.Equal(exitCode, e.ExitCode);
    }

    [Fact]
    public async Task ABadUserOrDirectoryIsNamed()
    {
        ProcessStartException user = await FailAsync(
            new ExecOptions { Command = ["id"], User = "bob" }
        );
        Assert.Equal(
            "Could not start id: user 'bob' is not in the image's /etc/passwd.",
            user.Message
        );
        Assert.Equal(125, user.ExitCode);

        ProcessStartException folder = await FailAsync(
            new ExecOptions { Command = ["id"], WorkingDirectory = "/nope" }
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
        ProcessStartException e = await FailAsync(new ExecOptions { Command = [path] });
        Assert.StartsWith($"Could not start {path}: {reason}", e.Message);
        Assert.Equal(exitCode, e.ExitCode);

        // The same through PATH, where the message names the file that was found.
        string name = Path.GetFileName(path);
        e = await FailAsync(new ExecOptions { Command = [name] });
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
        ProcessStartException e = await FailAsync(new ExecOptions { Command = ["/tmp/nope"] });
        Assert.Matches(
            @"^Could not start /tmp/nope: it needs /lib/ld-nope-\S+\.so\.1, which isn't in the image\.$",
            e.Message
        );
    }

    /// <summary>As a shell does: a file it can't run doesn't end the search.</summary>
    [Fact]
    public async Task ThePathSearchGoesOnAfterAFileThatCannotRun()
    {
        await Vm.WriteFileAsync("/a/tool", "#!/bin/sh\necho a"u8.ToArray(), ct: Timeout()); // not executable
        await WriteProgramAsync("/b/tool", "#!/no/shell\n"u8.ToArray());
        await WriteProgramAsync("/c/tool", "#!/bin/sh\necho c"u8.ToArray());
        ExecOptions options = new() { Command = ["tool"], Environment = { ["PATH"] = "/a:/b:/c" } };
        Assert.Equal(new ExecResult(0, "c\n", ""), await Vm.ExecAsync(options, Timeout()));

        ProcessStartException e = await FailAsync(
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
            new ExecOptions { Command = ["no-such-command"], Terminal = new TerminalSize(80, 24) }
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
        ExecResult left = await Vm.ExecAsync(["pgrep", "-f", "sleep 1000|init --exec"], ct);
        Assert.Equal(new ExecResult(1, "", ""), left);
    }

    async Task<int> CountAgentFilesAsync(CancellationToken ct)
    {
        ExecResult r = await Vm.ExecAsync(["sh", "-c", "ls /proc/1/fd | wc -l"], ct);
        return int.Parse(r.StdOut, CultureInfo.InvariantCulture);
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

    Task<ProcessStartException> FailAsync(ExecOptions options) =>
        Assert.ThrowsAsync<ProcessStartException>(() => Vm.StartProcessAsync(options, Timeout()));

    Task WriteProgramAsync(string path, byte[] content) =>
        Vm.WriteFileAsync(path, content, new GuestFileOptions { Mode = Executable }, Timeout());
}
