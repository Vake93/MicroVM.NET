namespace MicroVM.VmTests;

/// <summary>LinuxVmOptions.HostCommands: programs in the guest that run functions of the test.</summary>
[Trait("Category", "Vm")]
public class HostCommandTests(HostCommandTests.Fixture fixture)
    : IClassFixture<HostCommandTests.Fixture>
{
    private static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    private Task<ExecResult> ShellAsync(string script, string? user = null) =>
        fixture.Vm.ExecAsync(
            // A Windows checkout has CRLF in raw strings, which sh would take as part of the last word.
            new ExecOptions
            {
                Command = ["sh", "-c", script.ReplaceLineEndings("\n")],
                User = user,
            },
            Timeout()
        );

    [Theory]
    [InlineData(null)]
    [InlineData("nobody")]
    public async Task AScriptUsesThemLikeAnyCommand(string? user)
    {
        ExecResult r = await ShellAsync(
            """
            cd /tmp
            key=$(get-secret api)
            echo "key: $key"
            get-secret other || echo "exit code $?"
            printf 'one\ntwo\n' | save-text | tr a-z A-Z
            exit-with 42
            """,
            user
        );
        Assert.Equal("key: s3cret\nexit code 3\n/TMP: ONE\nTWO\n", r.StdOut);
        Assert.Equal("There is no secret 'other'.\n", r.StdErr);
        Assert.Equal(42, r.ExitCode);
    }

    [Fact]
    public async Task ArgumentsArriveAsTheyWere()
    {
        // The last ones would mean something to the agent's own binary, which the command is in truth.
        ExecResult r = await ShellAsync("show-arguments '' 'a b' 'ü\n' -- --help --exec x");
        Assert.Equal("[][a b][ü\n][--][--help][--exec][x]", r.StdOut);
        r = await ShellAsync("show-arguments --exec x y; show-arguments --read-file /etc/passwd");
        Assert.Equal("[--exec][x][y][--read-file][/etc/passwd]", r.StdOut);
        r = await ShellAsync("get-secret --help");
        Assert.Equal((0, "Prints a secret. Usage: get-secret NAME\n"), (r.ExitCode, r.StdOut));
        r = await ShellAsync("ln -sf /run/host/bin/show-arguments /tmp/link; /tmp/link x");
        Assert.Equal("[x]", r.StdOut);
    }

    [Fact]
    public async Task ACommandThatDoesNotReadItsInputLeavesItToTheLoop()
    {
        ExecResult r = await ShellAsync(
            @"printf 'a\nb\nc\n' | while read x; do show-arguments $x; done"
        );
        Assert.Equal("[a][b][c]", r.StdOut);
    }

    [Fact]
    public async Task LargeInputAndOutputArriveWhole()
    {
        ExecResult r = await ShellAsync(
            """
            head -c 60000001 /dev/urandom > /tmp/large
            sha256sum < /tmp/large
            copy < /tmp/large | sha256sum
            """
        );
        string[] sums = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, sums.Length);
        Assert.Equal(sums[0], sums[1]);
    }

    [Fact]
    public async Task ManyCallsAtOnceAllGetTheirAnswer()
    {
        ExecResult r = await ShellAsync(
            """
            for i in $(seq 300); do show-arguments $i > /tmp/many-$i & done
            wait
            for i in $(seq 300); do [ "$(cat /tmp/many-$i)" = "[$i]" ] || echo "wrong: $i"; done
            """
        );
        Assert.Equal(new ExecResult(0, "", ""), r);
    }

    [Theory]
    [InlineData("wait & sleep 0.2; kill $!; wait $!", 143)]
    [InlineData("wait & sleep 0.2; kill -9 $!; wait $!", 137)]
    [InlineData("endless | head -c 10 > /dev/null", 0)]
    [InlineData("endless > /dev/full", 1)]
    public async Task TheEndOfTheProgramCancelsTheFunction(string script, int exitCode)
    {
        fixture.Waiting.Reset();
        fixture.Ended.Reset();
        ExecResult r = await ShellAsync(
            "PATH=/run/host/bin:$PATH; "
                + script.Replace("wait &", "wait-forever &", StringComparison.Ordinal)
        );
        Assert.Equal(exitCode, r.ExitCode);
        Assert.True(fixture.Ended.Wait(TimeSpan.FromSeconds(10), Timeout()));
    }

    [Fact]
    public async Task CtrlCEndsACommandInATerminal()
    {
        fixture.Waiting.Reset();
        fixture.Ended.Reset();
        await using VmProcess shell = await fixture.Vm.StartProcessAsync(
            new ExecOptions { Command = ["sh"], Terminal = new TerminalSize(80, 24) },
            Timeout()
        );
        await shell.StandardInput.WriteAsync("wait-forever\n"u8.ToArray(), Timeout());
        Assert.True(fixture.Waiting.Wait(TimeSpan.FromSeconds(10), Timeout()));
        await shell.StandardInput.WriteAsync(new byte[] { 3 }, Timeout());
        Assert.True(fixture.Ended.Wait(TimeSpan.FromSeconds(10), Timeout()));
        await shell.StandardInput.WriteAsync("exit 7\n"u8.ToArray(), Timeout());
        await shell.StandardOutput.CopyToAsync(Stream.Null, Timeout());
        Assert.Equal(7, await shell.WaitForExitAsync(Timeout()));
    }

    [Fact]
    public async Task TheGuestCannotChangeThem()
    {
        ExecResult r = await ShellAsync(
            "rm /run/host/bin/copy; echo x > /run/host/bin/copy; ls /run/host/bin"
        );
        Assert.Equal(
            [
                "copy",
                "endless",
                "exit-with",
                "get-secret",
                "save-text",
                "show-arguments",
                "wait-forever",
            ],
            r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        );
        Assert.Contains("Read-only file system", r.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMainProcessHasThemFromItsStartAndAStopCancelsThem()
    {
        VmTest.RequireHypervisor();
        TaskCompletionSource<string> reported = new();
        TaskCompletionSource waiting = new();
        TaskCompletionSource cancelled = new();
        await using (
            LinuxVm vm = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Network = null,
                    Command = ["sh", "-c", "report $(id -u); wait-forever"],
                    HostCommands =
                    {
                        { "report", async (call, _) => reported.TrySetResult(call.Arguments[0]) },
                        {
                            "wait-forever",
                            async (_, ct) =>
                            {
                                waiting.TrySetResult();
                                try
                                {
                                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                                }
                                finally
                                {
                                    cancelled.TrySetResult();
                                }
                            }
                        },
                    },
                },
                Timeout()
            )
        )
        {
            Assert.Equal("0", await reported.Task.WaitAsync(Timeout()));
            await waiting.Task.WaitAsync(Timeout());
        }
        await cancelled.Task.WaitAsync(Timeout());
    }

    [Fact]
    public async Task AFunctionCanStopTheVm()
    {
        VmTest.RequireHypervisor();
        TaskCompletionSource<LinuxVm> started = new();
        TaskCompletionSource stopped = new();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Network = null,
                Command = ["sh", "-c", "stop-vm; sleep 1000"],
                HostCommands =
                {
                    {
                        "stop-vm",
                        async (_, _) =>
                        {
                            await (await started.Task).StopAsync(TimeSpan.Zero);
                            stopped.SetResult();
                        }
                    },
                },
            },
            Timeout()
        );
        started.SetResult(vm);
        await stopped.Task.WaitAsync(Timeout());
        Assert.Equal(VmState.Stopped, vm.State);
    }

    /// <summary>One VM without a network for the tests of the class, and the functions it can call.</summary>
    public sealed class Fixture : IAsyncLifetime
    {
        private LinuxVm? _vm;

        public LinuxVm Vm
        {
            get
            {
                VmTest.RequireHypervisor();
                return _vm ?? throw new InvalidOperationException("The shared VM did not start.");
            }
        }

        /// <summary>wait-forever has started.</summary>
        public ManualResetEventSlim Waiting { get; } = new();

        /// <summary>wait-forever or endless has ended, which they only do once the program is gone.</summary>
        public ManualResetEventSlim Ended { get; } = new();

        public async ValueTask InitializeAsync()
        {
            if (!LinuxVm.GetCapabilities().CanRun)
                return; // each test skips with the reason
            using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
            _vm = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Command = [],
                    Network = null,
                    Cpus = 2,
                    HostCommands =
                    {
                        { "get-secret", "Prints a secret. Usage: get-secret NAME", GetSecretAsync },
                        {
                            "show-arguments",
                            (call, _) =>
                                Task.FromResult(string.Concat(call.Arguments.Select(a => $"[{a}]")))
                        },
                        {
                            "save-text",
                            async (call, ct) =>
                                $"{call.WorkingDirectory}: {await call.ReadInputAsync(ct)}"
                        },
                        { "exit-with", (call, _) => Task.FromResult(int.Parse(call.Arguments[0])) },
                        {
                            "copy",
                            (call, ct) => call.StandardInput.CopyToAsync(call.StandardOutput, ct)
                        },
                        { "wait-forever", WaitAsync },
                        { "endless", WriteForeverAsync },
                    },
                },
                cts.Token
            );
        }

        private static async Task<string> GetSecretAsync(HostCommandCall call, CancellationToken ct)
        {
            await Task.Yield();
            return call.Arguments is ["api"]
                ? "s3cret"
                : throw new HostCommandException(
                    $"There is no secret '{call.Arguments[0]}'.",
                    exitCode: 3
                );
        }

        private async Task WaitAsync(HostCommandCall call, CancellationToken ct)
        {
            Waiting.Set();
            try
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
            }
            finally
            {
                Ended.Set();
            }
        }

        private async Task WriteForeverAsync(HostCommandCall call, CancellationToken ct)
        {
            byte[] data = new byte[100_000];
            try
            {
                while (true)
                    await call.StandardOutput.WriteAsync(data, ct);
            }
            finally
            {
                Ended.Set(); // not from the token: its callbacks can come after the write has failed
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_vm is not null)
                await _vm.DisposeAsync();
            Waiting.Dispose();
            Ended.Dispose();
        }
    }
}
