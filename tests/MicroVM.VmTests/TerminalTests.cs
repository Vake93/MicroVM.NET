namespace MicroVM.VmTests;

/// <summary>ExecOptions.Terminal, IVmProcess.ResizeTerminalAsync and LinuxVm.RunInteractiveAsync.</summary>
[Trait("Category", "Vm")]
public class TerminalTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    private LinuxVm Vm => fixture.Vm;

    private static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    private static readonly TerminalSize Size = new(120, 40);

    [Fact]
    public async Task TheProcessGetsATerminalOfTheGivenSizeAndOneOutputStream()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            ["sh", "-c", "tty; stty size; echo $TERM; echo to-stderr >&2; exit 3"],
            new ExecOptions { Terminal = Size },
            ct
        );
        string output = await new StreamReader(p.StandardOutput).ReadToEndAsync(ct);
        string errors = await new StreamReader(p.StandardError).ReadToEndAsync(ct);

        Assert.Equal(3, await p.WaitForExitAsync(ct));
        Assert.Matches(@"^/dev/pts/\d+\r\n40 120\r\nxterm-256color\r\nto-stderr\r\n$", output);
        Assert.Equal("", errors);
    }

    [Fact]
    public async Task ResizingReachesTheProcess()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess sh = await StartShellAsync(ct);
        TerminalOutput output = new(sh);

        await Type(sh, "stty size\r", ct);
        await output.WaitForAsync("40 120", ct);
        await sh.ResizeTerminalAsync(new TerminalSize(100, 30), ct);
        await Type(sh, "stty size\r", ct);
        await output.WaitForAsync("30 100", ct);
    }

    [Fact]
    public async Task CtrlCInterruptsTheForegroundCommandAndCtrlDEndsTheShell()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess sh = await StartShellAsync(ct);
        TerminalOutput output = new(sh);

        await Type(sh, "sleep 60\r", ct);
        await Vm.WaitForProcessAsync("sleep 60");
        await Type(sh, "\u0003echo after-$((1+1))\r", ct);
        await output.WaitForAsync("after-2", ct, seconds: 10); // long before sleep's 60 s

        await sh.StandardInput.DisposeAsync(); // Ctrl+D
        Assert.Equal(0, await sh.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
    }

    /// <summary>The kernel edits the line here, as head has no line editor of its own.</summary>
    [Fact]
    public async Task BackspaceErasesAWholeCharacter()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            ["sh", "-c", "head -n 1 | od -An -tx1"],
            new ExecOptions { Terminal = Size },
            ct
        );
        TerminalOutput output = new(p);

        await Type(p, "aé\u007fb\r", ct);
        await output.WaitForAsync(" 61 62 0a", ct);
        Assert.Equal(0, await p.WaitForExitAsync(ct));
    }

    [Fact]
    public async Task ANonRootUserGetsTheTerminalToo()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            ["sh", "-c", "tty && id -u"],
            new ExecOptions { User = "nobody", Terminal = Size },
            ct
        );
        string output = await new StreamReader(p.StandardOutput).ReadToEndAsync(ct);
        Assert.Equal(0, await p.WaitForExitAsync(ct));
        Assert.Matches(@"^/dev/pts/\d+\r\n65534\r\n$", output);
    }

    /// <summary>As when the guest has too many of them.</summary>
    [Fact]
    public async Task ATerminalThatCannotBeCreatedIsAFailedStart()
    {
        CancellationToken ct = Timeout();
        const string Most = "/proc/sys/kernel/pty/max";
        byte[] usual = await Vm.ReadFileAsync(Most, ct);
        await Vm.WriteFileAsync(Most, "0\n"u8.ToArray(), cancellationToken: ct);
        try
        {
            ProcessStartException e = await Assert.ThrowsAsync<ProcessStartException>(() =>
                StartShellAsync(ct)
            );
            Assert.Equal(125, e.ExitCode);
            Assert.Equal(
                "Could not start sh: could not open /dev/pts/ptmx: No space left on device.",
                e.Message
            );
            Assert.Equal(0, (await Vm.ExecAsync(["true"], ct)).ExitCode);
        }
        finally
        {
            await Vm.WriteFileAsync(Most, usual, cancellationToken: ct);
        }
        await using IVmProcess sh = await StartShellAsync(ct);
    }

    [Fact]
    public async Task ResizingAProcessWithoutATerminalFails()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(["sleep", "5"], ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => p.ResizeTerminalAsync(Size, ct));
    }

    /// <summary>
    /// In an app of its own: the piped path reads the app's stdin, and the test host's stdin carries xUnit's messages.
    /// </summary>
    [Fact]
    public async Task RedirectedInputGoesToTheGuestUntilItExitsAndTheRestStaysTheApps()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(180);
        using PipedVmApp app = PipedVmApp.Start(
            "sh",
            "-c",
            "test -t 0 || test -t 1 || { read line; echo \"guest read: $line\"; exit 4; }"
        );

        await app.WriteLineAsync("one", ct);
        await app.WaitForOutputAsync("guest read: one", ct);
        await app.WaitForStatusAsync("Shell exited with code 4.", ct);
        // Nothing of the session may still be reading: this line is the app's.
        await app.WriteLineAsync("two", ct);
        await app.WaitForOutputAsync("app read: two", ct);
        Assert.Equal(4, await app.WaitForExitAsync(ct));
    }

    /// <summary>As in <c>app &lt; file</c>.</summary>
    [Fact]
    public async Task TheEndOfRedirectedInputReachesTheGuest()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(180);
        using PipedVmApp app = PipedVmApp.Start(
            "sh",
            "-c",
            "echo \"got $(wc -c) bytes\"; echo to-stderr >&2; exit 4"
        );

        await app.WriteLineAsync("12345", ct);
        app.CloseInput();
        await app.WaitForOutputAsync("got 6 bytes", ct);
        await app.WaitForStatusAsync("to-stderr", ct);
        await app.WaitForStatusAsync("Shell exited with code 4.", ct);
        Assert.Equal(4, await app.WaitForExitAsync(ct));
    }

    private Task<IVmProcess> StartShellAsync(CancellationToken ct) =>
        Vm.StartProcessAsync(["sh"], new ExecOptions { Terminal = Size }, ct);

    private static async Task Type(IVmProcess p, string text, CancellationToken ct) =>
        await p.StandardInput.WriteAsync(Encoding.UTF8.GetBytes(text), ct);

    /// <summary>Collects a process's terminal output in the background.</summary>
    private sealed class TerminalOutput
    {
        private readonly VmTest.ConsoleWatcher _text = new();

        public TerminalOutput(IVmProcess p) =>
            _ = Task.Run(async () =>
            {
                byte[] buffer = new byte[4096];
                int n;
                while ((n = await p.StandardOutput.ReadAsync(buffer)) > 0)
                    _text.Append(Encoding.UTF8.GetString(buffer, 0, n));
            });

        public async Task WaitForAsync(string text, CancellationToken ct, int seconds = 20)
        {
            using CancellationTokenSource deadline =
                CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
            await _text.WaitForAsync(text, deadline.Token);
        }
    }
}
