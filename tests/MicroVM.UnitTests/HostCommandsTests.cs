using System.Net.Sockets;
using MicroVM.Agent;

namespace MicroVM.UnitTests;

/// <summary>The host side of host commands, with the guest's program played by the test.</summary>
public class HostCommandsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReturnedTextIsTheOutputAsItIs()
    {
        await using FakeGuest guest = new(
            new()
            {
                {
                    "greet",
                    (call, _) =>
                        Task.FromResult(
                            $"{string.Join('+', call.Arguments)} in {call.WorkingDirectory}\nü"
                        )
                },
            }
        );
        Result result = await guest.RunAsync("greet", "a", "b c");
        Assert.Equal(new Result(0, "a+b c in /work\nü", ""), result);
    }

    [Fact]
    public async Task LongTextArrivesWhole()
    {
        string text = string.Concat(Enumerable.Range(0, 50_000).Select(i => $"{i}\n"));
        await using FakeGuest guest = new(new() { { "long", (_, _) => Task.FromResult(text) } });
        Assert.Equal(new Result(0, text, ""), await guest.RunAsync("long"));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(255, 255)]
    [InlineData(256, 255)] // which a program would turn into 0
    [InlineData(-1, 255)]
    public async Task AReturnedNumberIsTheExitCode(int returned, int exitCode)
    {
        await using FakeGuest guest = new(
            new()
            {
                {
                    "query",
                    async (call, ct) =>
                    {
                        await call.StandardOutput.WriteAsync("out"u8.ToArray(), ct);
                        await call.StandardError.WriteAsync("err"u8.ToArray(), ct);
                        return returned;
                    }
                },
            }
        );
        Assert.Equal(new Result(exitCode, "out", "err"), await guest.RunAsync("query"));
    }

    [Fact]
    public async Task AFunctionThatReturnsNothingSucceeds()
    {
        string? seen = null;
        HostCommandCollection commands = new()
        {
            {
                "notify",
                async (call, ct) =>
                {
                    await Task.Yield();
                    seen = call.Arguments[0];
                }
            },
        };
        await using FakeGuest guest = new(commands);
        Assert.Equal(new Result(0, "", ""), await guest.RunAsync("notify", "hi"));
        Assert.Equal("hi", seen);
    }

    [Fact]
    public async Task OnlyAHostCommandExceptionTellsTheGuestWhatWentWrong()
    {
        await using FakeGuest guest = new(
            new()
            {
                {
                    "known",
                    (_, _) => Task.FromException(new HostCommandException("No such key.", 3))
                },
                { "unknown", (_, _) => Task.FromException(new IOException("C:\\private")) },
                {
                    "described",
                    "Usage: described",
                    (_, _) => Task.FromException(new IOException("C:\\private"))
                },
            }
        );
        Assert.Equal(new Result(3, "", "No such key.\n"), await guest.RunAsync("known"));
        Assert.Equal(
            new Result(1, "", "unknown: the command failed on the host.\n"),
            await guest.RunAsync("unknown")
        );
        Assert.Equal(
            new Result(1, "", "described: the command failed on the host. See described --help.\n"),
            await guest.RunAsync("described")
        );
        Assert.Equal(
            new Result(127, "", "other: no such host command\n"),
            await guest.RunAsync("other")
        );
    }

    [Fact]
    public async Task HelpPrintsTheDescriptionIfThereIsOne()
    {
        static Task<string> Echo(IHostCommandCall call, CancellationToken ct) =>
            Task.FromResult(string.Join(' ', call.Arguments));
        await using FakeGuest guest = new(
            new() { { "with", "Usage: with NAME", Echo }, { "without", Echo } }
        );
        Assert.Equal(
            new Result(0, "Usage: with NAME\n", ""),
            await guest.RunAsync("with", "--help")
        );
        Assert.Equal(new Result(0, "x --help", ""), await guest.RunAsync("with", "x", "--help"));
        Assert.Equal(new Result(0, "--help", ""), await guest.RunAsync("without", "--help"));
    }

    [Fact]
    public async Task InputIsAskedForOnlyWhenTheFunctionReadsIt()
    {
        await using FakeGuest guest = new(
            new()
            {
                {
                    "save",
                    async (call, ct) =>
                    {
                        await call.StandardOutput.WriteAsync("ready"u8.ToArray(), ct);
                        return await call.ReadInputAsync(ct);
                    }
                },
            }
        );
        await using Program program = await guest.StartAsync("save");
        Assert.Equal(FrameType.Stdout, (await program.ReadAsync()).Type);
        Frame wanted = await program.ReadAsync(); // after the output, so not before the function read
        Assert.Equal(FrameType.StdinTaken, wanted.Type);
        Assert.Equal(AgentProtocol.StdinWindow, (int)Frames.ReadUInt(wanted.Payload));
        for (int i = 0; i < AgentProtocol.StdinWindow / 2; i++)
            await program.SendAsync(Frames.Data(FrameType.Stdin, "ü"u8[..(1 + i % 2)]));
        wanted = await program.ReadAsync();
        Assert.Equal(AgentProtocol.StdinWindow / 2, (int)Frames.ReadUInt(wanted.Payload));
        await program.SendAsync(Frames.Data(FrameType.Stdin, "."u8));
        await program.SendAsync(Frames.Empty(FrameType.CloseStdin));
        Result result = await program.ResultAsync();
        Assert.Equal(0, result.ExitCode);
        Assert.EndsWith(".", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheEndOfTheProgramCancelsTheFunction()
    {
        TaskCompletionSource<Exception> read = new();
        TaskCompletionSource cancelled = new();
        await using FakeGuest guest = new(
            new()
            {
                {
                    "wait",
                    async (call, ct) =>
                    {
                        try
                        {
                            await call.ReadInputAsync(CancellationToken.None);
                        }
                        catch (Exception e)
                        {
                            read.SetResult(e);
                        }
                        try
                        {
                            await Until.CancelledAsync(ct);
                        }
                        finally
                        {
                            cancelled.SetResult();
                        }
                    }
                },
            }
        );
        Program program = await guest.StartAsync("wait");
        Assert.Equal(FrameType.StdinTaken, (await program.ReadAsync()).Type);
        await program.DisposeAsync();
        Assert.IsType<IOException>(await read.Task.WaitAsync(Ct));
        await cancelled.Task.WaitAsync(Ct);
    }

    [Fact]
    public async Task TheEndOfTheVmCancelsTheFunctionWithoutWaitingForIt()
    {
        TaskCompletionSource started = new();
        TaskCompletionSource cancelled = new();
        using ManualResetEventSlim release = new();
        await using FakeGuest guest = new(
            new()
            {
                {
                    "wait",
                    async (_, ct) =>
                    {
                        // Not disposed: this function may end before the callback's turn, and that would remove it.
                        ct.Register(() =>
                        {
                            cancelled.SetResult();
                            release.Wait(CancellationToken.None);
                        });
                        started.SetResult();
                        await Until.CancelledAsync(ct);
                    }
                },
            }
        );
        await using Program program = await guest.StartAsync("wait");
        await started.Task.WaitAsync(Ct);
        try
        {
            await Task.Run(guest.Vm.Halt, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        finally
        {
            release.Set();
        }
    }

    /// <summary>A function that writes without its token would otherwise wait until the VM is disposed.</summary>
    [Fact]
    public async Task TheEndOfTheVmEndsAWriteThatTheGuestDoesNotTake()
    {
        TaskCompletionSource<Exception> failed = new();
        HostCommandCollection commands = new()
        {
            {
                "write",
                async (call, _) =>
                {
                    try
                    {
                        await call.StandardOutput.WriteAsync(new byte[1], CancellationToken.None);
                    }
                    catch (Exception e)
                    {
                        failed.SetResult(e);
                    }
                }
            },
        };
        StuckStream connection = new(
            new HostCommandStart("write", [], "/").Encode(),
            freeWrites: 0
        );
        int connections = 0;
        FakeVm fake = new(async ct =>
        {
            if (Interlocked.Increment(ref connections) > 1)
                await Until.CancelledAsync(ct);
            return connection;
        });
        await using LinuxVm vm = fake.CreateLinuxVm();
        new HostCommandServer(vm, commands).Start();
        await connection.Stuck.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        fake.Halt();
        Assert.IsType<IOException>(await failed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task AtMost64RunAtOnce()
    {
        TaskCompletionSource full = new();
        TaskCompletionSource finish = new();
        int running = 0;
        await using FakeGuest guest = new(
            new()
            {
                {
                    "wait",
                    async (_, ct) =>
                    {
                        if (Interlocked.Increment(ref running) == HostCommandServer.MaxRunning)
                            full.SetResult();
                        await finish.Task.WaitAsync(ct);
                    }
                },
            }
        );
        List<Program> programs = [];
        for (int i = 0; i < HostCommandServer.MaxRunning; i++)
            programs.Add(await guest.StartAsync("wait"));
        await full.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // The host opens the connections for more programs before it runs a function.
        Assert.Equal(HostCommandServer.MaxRunning, guest.Connections);
        Task<Program> oneMore = guest.StartAsync("wait");

        finish.SetResult();
        foreach (Program program in programs)
        {
            Assert.Equal(0, (await program.ResultAsync()).ExitCode);
            await program.DisposeAsync();
        }
        await using Program last = await oneMore.WaitAsync(Ct);
        Assert.Equal(0, (await last.ResultAsync()).ExitCode);
    }

    [Fact]
    public async Task FailedConnectionsAreTriedAgainAfterAWhile()
    {
        int attempts = 0;
        TestClock clock = new();
        // At once, as when the VM is being disposed: trying again without a wait would never return.
        await using FakeGuest guest = new(
            new() { { "x", (_, _) => Task.FromResult("done") } },
            failure: () =>
                Interlocked.Increment(ref attempts) <= 4 ? new ObjectDisposedException("vm") : null,
            clock
        );
        Assert.Equal(4, attempts);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(
            new Result(0, "done", ""),
            await guest.RunAsync("x").WaitAsync(TimeSpan.FromSeconds(10), Ct)
        );
    }

    [Fact]
    public async Task NoCommandsMeansNoConnections()
    {
        await using FakeGuest guest = new([]);
        Assert.Equal(0, guest.Connections);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("-x")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("ü")]
    [InlineData("a\0")]
    [InlineData("a2345678901234567890123456789012345678901234567890123456789012345")]
    public void ABadNameIsRejected(string name) =>
        Assert.ThrowsAny<ArgumentException>(() =>
            new HostCommandCollection().Add(name, (_, _) => Task.CompletedTask)
        );

    [Fact]
    public void TheCollectionCanBeListedAndTakesANameOnce()
    {
        HostCommandCollection commands = new()
        {
            { "get-secret", "Prints a secret.", (_, _) => Task.FromResult("") },
            { "a.b_C-1", (_, _) => Task.FromResult(0) },
        };
        Assert.Equal(
            [("get-secret", "Prints a secret."), ("a.b_C-1", null)],
            commands.Select(c => (c.Name, c.Description))
        );
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            commands.Add("get-secret", (_, _) => Task.CompletedTask)
        );
        Assert.Contains("already a host command 'get-secret'", e.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() =>
            commands.Add("x", " ", (_, _) => Task.CompletedTask)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() => new HostCommandException("x", 0));
    }

    [Theory]
    [InlineData("/run")]
    [InlineData("/run/host")]
    [InlineData("/run/host/bin/")]
    public void AShareCannotHideTheCommands(string guestPath)
    {
        LinuxVmOptions options = new() { Image = "alpine", Shares = { new Share(".", guestPath) } };
        options.Validate();
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            (
                options with
                {
                    HostCommands = new() { { "x", (_, _) => Task.CompletedTask } },
                }
            ).Validate()
        );
        Assert.Equal(nameof(LinuxVmOptions.Shares), e.ParamName);
    }

    [Theory]
    [InlineData("/run/hosts")]
    [InlineData("/run/x")]
    [InlineData("/srv/run")]
    public void OtherSharesGoWithCommands(string guestPath) =>
        new LinuxVmOptions
        {
            Image = "alpine",
            Shares = { new Share(".", guestPath) },
            HostCommands = new() { { "x", (_, _) => Task.CompletedTask } },
        }.Validate();

    [Theory]
    [InlineData(null, "/run/host/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin")]
    [InlineData("/opt/bin", "/run/host/bin:/opt/bin")]
    [InlineData("", "/run/host/bin")]
    public void TheCommandsComeFirstOnThePath(string? path, string expected)
    {
        LinuxVmOptions options = new()
        {
            Image = "x",
            HostCommands = { { "x", (_, _) => Task.CompletedTask } },
        };
        if (path is not null)
            options.Environment["PATH"] = path;
        ExecStart start = ExecRequests.ForExec(null, options, ["true"]);
        Assert.Equal(expected, start.Env["PATH"]);
    }

    private sealed record Result(int ExitCode, string Output, string Error);

    /// <summary>Takes the connections that the host opens, as the agent does.</summary>
    private sealed class FakeGuest : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly LinuxVm _running;

        private int _connections;

        public FakeGuest(
            HostCommandCollection commands,
            Func<Exception?>? failure = null,
            TimeProvider? clock = null
        )
        {
            _listener.Start();
            Vm = new FakeVm(ct => failure?.Invoke() is { } e ? throw e : ConnectAsync(ct));
            _running = Vm.CreateLinuxVm(clock: clock);
            new HostCommandServer(_running, commands).Start();
        }

        private async Task<Stream> ConnectAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _connections);
            TcpClient client = new();
            await client.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, ct);
            return client.GetStream();
        }

        public FakeVm Vm { get; }

        /// <summary>How many the host has opened, or begun to.</summary>
        public int Connections => Volatile.Read(ref _connections);

        public async Task<Program> StartAsync(string name, params string[] arguments)
        {
            TcpClient client = await _listener.AcceptTcpClientAsync(Ct);
            Program program = new(new FrameStream(client.GetStream()));
            await program.SendAsync(new HostCommandStart(name, arguments, "/work").Encode());
            return program;
        }

        public async Task<Result> RunAsync(string name, params string[] arguments)
        {
            await using Program program = await StartAsync(name, arguments);
            return await program.ResultAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Vm.Halt();
            await _running.DisposeAsync();
            _listener.Dispose();
        }
    }

    private sealed class Program(FrameStream frames) : IAsyncDisposable
    {
        public Task SendAsync(ReadOnlyMemory<byte> frame) => frames.WriteAsync(frame, Ct);

        public async ValueTask<Frame> ReadAsync()
        {
            Frame? frame = await frames.ReadAsync(Ct);
            Assert.True(frame.HasValue, "The host closed the connection.");
            return frame.Value;
        }

        public async Task<Result> ResultAsync()
        {
            using MemoryStream output = new();
            using MemoryStream error = new();
            while (true)
            {
                Frame f = await ReadAsync();
                if (f.Type == FrameType.Exited)
                    return new Result(
                        Exited.Decode(f.Payload).ExitCode,
                        Encoding.UTF8.GetString(output.ToArray()),
                        Encoding.UTF8.GetString(error.ToArray())
                    );
                Assert.True(f.Type is FrameType.Stdout or FrameType.Stderr, $"Got {f.Type}.");
                (f.Type == FrameType.Stdout ? output : error).Write(f.Payload);
            }
        }

        public ValueTask DisposeAsync() => frames.DisposeAsync();
    }
}
