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
            new ExecOptions
            {
                Command = ["sh", "-c", "tty; stty size; echo $TERM; echo to-stderr >&2; exit 3"],
                Terminal = Size,
            },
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
    [Theory]
    [InlineData("é")]
    [InlineData("😀")]
    public async Task BackspaceErasesAWholeCharacter(string character)
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions { Command = ["sh", "-c", "head -n 1 | od -An -tx1"], Terminal = Size },
            ct
        );
        TerminalOutput output = new(p);

        await Type(p, $"a{character}\u007fb\r", ct);
        await output.WaitForAsync(" 61 62 0a", ct);
        Assert.Equal(0, await p.WaitForExitAsync(ct));
    }

    [Fact]
    public async Task ANonRootUserGetsTheTerminalToo()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions
            {
                Command = ["sh", "-c", "tty && id -u"],
                User = "nobody",
                Terminal = Size,
            },
            ct
        );
        string output = await new StreamReader(p.StandardOutput).ReadToEndAsync(ct);
        Assert.Equal(0, await p.WaitForExitAsync(ct));
        Assert.Matches(@"^/dev/pts/\d+\r\n65534\r\n$", output);
    }

    [Fact]
    public async Task ResizingAProcessWithoutATerminalFails()
    {
        CancellationToken ct = Timeout();
        await using IVmProcess p = await Vm.StartProcessAsync(
            new ExecOptions { Command = ["sleep", "5"] },
            ct
        );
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

    private Task<IVmProcess> StartShellAsync(CancellationToken ct) =>
        Vm.StartProcessAsync(new ExecOptions { Command = ["sh"], Terminal = Size }, ct);

    private static async Task Type(IVmProcess p, string text, CancellationToken ct) =>
        await p.StandardInput.WriteAsync(Encoding.UTF8.GetBytes(text), ct);

    /// <summary>Collects a process's terminal output in the background.</summary>
    private sealed class TerminalOutput
    {
        private readonly StringBuilder _text = new();
        private readonly Lock _lock = new();

        public TerminalOutput(IVmProcess p) =>
            _ = Task.Run(async () =>
            {
                byte[] buffer = new byte[4096];
                int n;
                while ((n = await p.StandardOutput.ReadAsync(buffer)) > 0)
                    lock (_lock)
                        _text.Append(Encoding.UTF8.GetString(buffer, 0, n));
            });

        public async Task WaitForAsync(string text, CancellationToken ct, int seconds = 20)
        {
            using CancellationTokenSource deadline =
                CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
            while (true)
            {
                lock (_lock)
                    if (_text.ToString().Contains(text, StringComparison.Ordinal))
                        return;
                try
                {
                    await Task.Delay(50, deadline.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    lock (_lock)
                        Assert.Fail($"'{text}' did not appear. Terminal output:\n{_text}");
                }
            }
        }
    }
}
