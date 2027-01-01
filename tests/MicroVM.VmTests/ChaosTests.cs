using System.Net;
using System.Runtime.CompilerServices;
using MicroVM.Agent;
using MicroVM.Hosting;
using MicroVM.Tests;
using Xunit.Sdk;

namespace MicroVM.VmTests;

/// <summary>
/// Many random calls of every kind at once, over connections that split the data at odd places and, in some runs, are
/// lost. Results are checked, and in the end nothing may be left behind in the guest or on the host.
/// </summary>
[Trait("Category", "Vm")]
public class ChaosTests
{
    // The guest's processes are told apart by their user when the run looks for what was left behind.
    private const string CommandUser = "nobody";
    private const string ServerUser = "daemon";
    private const int EchoPort = 9000;
    private const int AnswerEarlyPort = 9001;
    private const int DyingPort = 9002;

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task ManyCallsAtOnceGiveRightResultsAndLeaveNothingBehind(
        int cpus,
        bool loseConnections
    )
    {
        VmTest.RequireHypervisor();
        ChaosRun run = new();
        CancellationToken ct = VmTest.Timeout(run.Duration + TimeSpan.FromMinutes(3));
        ChaosConnections connections = new(run.Seed, loseConnections);
        HostFunctions functions = new();
        LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Network = null,
                Cpus = cpus,
                MemoryMb = 2048, // for files that lost calls leave in /tmp
                HostCommands =
                {
                    { "chaos-copy", functions.CopyAsync },
                    { "chaos-text", functions.TextAsync },
                    { "chaos-endless", functions.EndlessAsync },
                    { "chaos-wait", functions.WaitAsync },
                },
            },
            ct
        );
        await using (vm)
        {
            await StartServerAsync(vm, $"nc -lk -p {EchoPort} -e cat", EchoPort, ct);
            await StartServerAsync(
                vm,
                $"nc -lk -p {AnswerEarlyPort} -e sh -c 'head -c 1 >/dev/null; echo too large'",
                AnswerEarlyPort,
                ct
            );
            await StartServerAsync(
                vm,
                $"nc -lk -p {DyingPort} -e sh -c 'head -c 1 >/dev/null; kill -9 $$'",
                DyingPort,
                ct
            );
            // The agent keeps two helpers that have copied files for the next ones.
            await Task.WhenAll(
                Enumerable.Range(0, 20).Select(_ => vm.ReadFileAsync("/etc/passwd", ct))
            );
            string[] filesBefore = await ListAgentFilesAsync(vm, ct);

            IVmInstance instance = Instance(vm);
            Instance(vm) = new ChaosVm(instance, connections);
            await run.RunAsync(16, async (random, id, name, callCt) =>
            {
                connections.StartCall(id);
                try
                {
                    await new Client(vm, random, id, connections).RunAsync(name, callCt);
                }
                catch (Exception e) when (connections.Explains(id, e)) { }
            });
            Instance(vm) = instance;
            // Kept ones may be lost, or about to be. From now on each call opens its own, straight to the VM.
            await vm.Connections.CloseAsync();

            TimeSpan soon = TimeSpan.FromSeconds(15);
            await run.ExpectAsync("Running host commands", 0, soon, () => functions.Running);
            try
            {
                await CheckNothingIsLeftAsync(vm, run, filesBefore, ct);
            }
            catch (Exception e)
            {
                run.AddProblem($"Looking for what was left behind in the guest failed: {e}");
            }
            string console = instance.ReadConsoleTail();
            if (console.Contains("microvm-agent", StringComparison.Ordinal))
                run.AddProblem($"The agent reported errors on the console:\n{console}");
        }
        await run.ExpectAsync("The host's open connections", 0, TimeSpan.FromSeconds(5), () =>
            connections.Open
        );
        run.AssertNoProblems();
        Assert.Equal(loseConnections, connections.Lost > 0);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_vm")]
    private static extern ref IVmInstance Instance(LinuxVm vm);

    private static async Task StartServerAsync(
        LinuxVm vm,
        string command,
        int port,
        CancellationToken ct
    )
    {
        await vm.StartProcessAsync(
            ["sh", "-c", "exec " + command],
            new ExecOptions { User = ServerUser },
            ct
        );
        await vm.WaitForListenerAsync(port, ct);
    }

    private static async Task CheckNothingIsLeftAsync(
        LinuxVm vm,
        ChaosRun run,
        string[] filesBefore,
        CancellationToken ct
    )
    {
        try
        {
            // The servers themselves, and nothing that they or the calls started.
            await vm.WaitUntilAsync(
                $"[ $(ps -o user | grep -c {CommandUser}) = 0 ] && [ $(ps -o user | grep -c {ServerUser}) = 3 ]",
                ct,
                seconds: 15
            );
        }
        catch (XunitException e) // the check's answer, not a failure to ask
        {
            run.AddProblem($"Processes were left behind in the guest: {e.Message}");
        }
        string[] files = await ListAgentFilesAsync(vm, ct);
        for (int i = 0; i < 50 && files.Length > filesBefore.Length; i++)
        {
            await Task.Delay(300, ct);
            files = await ListAgentFilesAsync(vm, ct);
        }
        if (files.Length > filesBefore.Length)
            run.AddProblem(
                $"The agent has {files.Length} open files instead of {filesBefore.Length}:\n{string.Join('\n', files)}\n\nBefore:\n{string.Join('\n', filesBefore)}"
            );
    }

    /// <summary>What the agent has open, but for the connections that wait for a next call.</summary>
    private static async Task<string[]> ListAgentFilesAsync(LinuxVm vm, CancellationToken ct)
    {
        while (vm.Connections.Take() is { } idle)
            await idle.DisposeAsync();
        // By then the agent has replaced the waiting helper that became this command.
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", "sleep 0.2; for f in /proc/1/fd/*; do readlink $f; done | sort"],
            ct
        );
        return r.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>The real VM, but for its connections.</summary>
    private sealed class ChaosVm(IVmInstance vm, ChaosConnections connections) : IVmInstance
    {
        public event Action<ReadOnlyMemory<byte>>? ConsoleOutput
        {
            add => vm.ConsoleOutput += value;
            remove => vm.ConsoleOutput -= value;
        }

        public Task Halted => vm.Halted;

        public bool Ended => vm.Ended;

        public async Task<Stream> ConnectVsockAsync(uint port, CancellationToken ct) =>
            connections.Wrap(
                await vm.ConnectVsockAsync(port, ct),
                forHostCommand: port == AgentProtocol.HostCommandVsockPort
            );

        public Task StartAsync(CancellationToken ct) => vm.StartAsync(ct);

        public Task<Stream> AcceptVsockAsync(uint port, CancellationToken ct) =>
            vm.AcceptVsockAsync(port, ct);

        public Task<IPAddress> MapHostAddressAsync(IPAddress hostAddress, CancellationToken ct) =>
            vm.MapHostAddressAsync(hostAddress, ct);

        public string ReadConsoleTail() => vm.ReadConsoleTail();

        public string ReadVmmLog() => vm.ReadVmmLog();

        public Task WriteConsoleAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
            vm.WriteConsoleAsync(data, ct);

        public ValueTask DisposeAsync() => vm.DisposeAsync();
    }

    /// <summary>What the guest's programs can run, and how many run now.</summary>
    private sealed class HostFunctions
    {
        private int _running;

        public int Running => Volatile.Read(ref _running);

        public Task<int> CopyAsync(IHostCommandCall call, CancellationToken ct) =>
            CountAsync(() => call.StandardInput.CopyToAsync(call.StandardOutput, ct));

        public Task<int> EndlessAsync(IHostCommandCall call, CancellationToken ct) =>
            CountAsync(async () =>
            {
                while (true)
                    await call.StandardOutput.WriteAsync(new byte[10_000], ct);
            });

        /// <summary>Only its token can end it.</summary>
        public Task<int> WaitAsync(IHostCommandCall call, CancellationToken ct) =>
            CountAsync(() => Until.CancelledAsync(ct));

        public Task<string> TextAsync(IHostCommandCall call, CancellationToken ct) =>
            Task.FromResult(
                new string('x', int.Parse(call.Arguments[0], CultureInfo.InvariantCulture))
            );

        private async Task<int> CountAsync(Func<Task> work)
        {
            Interlocked.Increment(ref _running);
            try
            {
                await work();
                return 0;
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    /// <summary>One or a few calls that belong together, chosen by the random numbers.</summary>
    private sealed class Client(LinuxVm vm, Random random, long id, ChaosConnections connections)
    {
        private readonly int _count = random.Next(random.GetItems([20, 5_000, 300_000], 1)[0]);

        public Task RunAsync(Action<string> name, CancellationToken ct)
        {
            (string what, Func<CancellationToken, Task> call) = random.GetItems(Calls, 1)[0];
            name(what);
            return call(ct);
        }

        private (string, Func<CancellationToken, Task>)[] Calls =>
            [
                ("exec: echo of its input", EchoAsync),
                ("exec: output, errors and exit code", OutputAsync),
                ("exec: cancelled", CancelExecAsync),
                ("exec: disposed while it writes", DisposeAsync),
                ("exec: signal", SignalAsync),
                ("exec: exits without reading its input", ExitEarlyAsync),
                ("exec: no such command", MissingCommandAsync),
                ("exec: in a terminal", TerminalAsync),
                ("file: written and read", FileAsync),
                ("file: none there", MissingFileAsync),
                ("file: write cancelled", CancelWriteAsync),
                ("file: read cancelled", CancelReadAsync),
                ("connect: echo", ConnectAsync),
                ("connect: answered before the end of the upload", AnswerEarlyAsync),
                ("connect: server dies during the upload", ServerDiesAsync),
                ("connect: left early", LeaveAsync),
                ("host command: copy and text", HostCommandAsync),
                ("host command: ends while the function writes", EndHostCommandAsync),
                ("host command: killed while the function waits", KillHostCommandAsync),
            ];

        private static ExecOptions Options => new() { User = CommandUser };

        private async Task EchoAsync(CancellationToken ct)
        {
            await using IVmProcess cat = await vm.StartProcessAsync(["cat"], Options, ct);
            Task write = WriteAndCloseAsync();
            write.ObserveFault(); // the read may throw first
            Expect(_count, await Pattern.ReadToEndAsync(cat.StandardOutput, id, ct));
            await write;
            Expect(0, await cat.WaitForExitAsync(ct));

            async Task WriteAndCloseAsync()
            {
                await WriteAsync(cat.StandardInput, ct);
                await cat.StandardInput.DisposeAsync();
            }
        }

        private async Task OutputAsync(CancellationToken ct)
        {
            int errors = random.Next(100_000);
            int exitCode = random.Next(256);
            ExecResult r = await ShellAsync(
                $"head -c {_count} /dev/zero; head -c {errors} /dev/zero >&2; exit {exitCode}",
                ct
            );
            Expect(
                (_count, errors, exitCode),
                (r.StandardOutput.Length, r.StandardError.Length, r.ExitCode)
            );
        }

        private Task CancelExecAsync(CancellationToken ct) =>
            CancelAsync(
                stop => ShellAsync("sleep 1000 & head -c 200000 /dev/zero; wait", stop),
                ct
            );

        private async Task DisposeAsync(CancellationToken ct)
        {
            await using IVmProcess p = await vm.StartProcessAsync(
                ["sh", "-c", "sleep 1000 & yes"],
                Options,
                ct
            );
            await p.StandardOutput.ReadExactlyAsync(new byte[1 + random.Next(100_000)], ct);
        }

        private async Task SignalAsync(CancellationToken ct)
        {
            await using IVmProcess p = await vm.StartProcessAsync(["sleep", "1000"], Options, ct);
            await p.SignalAsync(15, ct);
            Expect(128 + 15, await p.WaitForExitAsync(ct));
        }

        private async Task ExitEarlyAsync(CancellationToken ct)
        {
            await using IVmProcess p = await vm.StartProcessAsync(
                ["sh", "-c", "head -c 1 >/dev/null; exit 3"],
                Options,
                ct
            );
            try
            {
                await WriteAsync(p.StandardInput, ct);
                await p.StandardInput.DisposeAsync();
            }
            catch (InvalidOperationException) { } // it has exited
            Expect(3, await p.WaitForExitAsync(ct));
        }

        private async Task MissingCommandAsync(CancellationToken ct)
        {
            try
            {
                await vm.ExecAsync(["no-such-command"], Options, ct);
                throw new ChaosException($"Call {id}: a command that doesn't exist ran.");
            }
            catch (ProcessStartException e)
            {
                Expect(127, e.ExitCode);
            }
        }

        private async Task TerminalAsync(CancellationToken ct)
        {
            TerminalSize size = new(2 + random.Next(200), 2 + random.Next(100)); // stty takes 1 for unknown
            ExecResult r = await vm.ExecAsync(
                ["sh", "-c", "stty size; exit 5"],
                new ExecOptions { User = CommandUser, Terminal = size },
                ct
            );
            Expect((5, $"{size.Rows} {size.Columns}\r\n"), (r.ExitCode, r.StandardOutput));
        }

        private async Task FileAsync(CancellationToken ct)
        {
            string path = $"/tmp/file-{id}";
            byte[] content = Pattern.Bytes(id, _count);
            await vm.WriteFileAsync(path, content, new() { Owner = CommandUser }, ct);
            byte[] back = await vm.ReadFileAsync(path, ct);
            Expect(_count, back.Length);
            Pattern.Check(id, 0, back);
            ExecResult r = await ShellAsync($"wc -c <{path}; rm {path}", ct);
            Expect($"{_count}\n", r.StandardOutput);
        }

        private async Task MissingFileAsync(CancellationToken ct)
        {
            try
            {
                await vm.ReadFileAsync($"/tmp/none-{id}", ct);
                throw new ChaosException($"Call {id}: a file that doesn't exist was read.");
            }
            catch (FileNotFoundException) { }
        }

        private async Task CancelWriteAsync(CancellationToken ct)
        {
            string path = $"/tmp/cancelled-{id}";
            await CancelAsync(
                stop =>
                    vm.WriteFileAsync(
                        path,
                        Pattern.Bytes(id, 300_000),
                        new() { Owner = CommandUser },
                        stop
                    ),
                ct
            );
            await ShellAsync($"rm -f {path}", ct);
        }

        private Task CancelReadAsync(CancellationToken ct) =>
            CancelAsync(stop => vm.ReadFileAsync("/bin/busybox", stop), ct);

        private async Task ConnectAsync(CancellationToken ct)
        {
            await using VmConnection c = await vm.ConnectAsync(EchoPort, ct);
            Task write = WriteAndEndAsync();
            write.ObserveFault();
            Expect(_count, await Pattern.ReadToEndAsync(c, id, ct));
            await write;

            async Task WriteAndEndAsync()
            {
                await WriteAsync(c, ct);
                await c.CompleteWritesAsync(ct);
            }
        }

        private async Task AnswerEarlyAsync(CancellationToken ct)
        {
            await using VmConnection c = await vm.ConnectAsync(AnswerEarlyPort, ct);
            await c.WriteAsync(new byte[1], ct);
            Task write = WriteAsync(c, ct);
            write.ObserveFault();
            byte[] answer = new byte["too large\n".Length];
            int n = await c.ReadAtLeastAsync(answer, answer.Length, false, ct);
            Expect("too large\n", Encoding.ASCII.GetString(answer, 0, n));
            try
            {
                await write;
            }
            catch (IOException) { } // the server has closed the connection
        }

        private async Task ServerDiesAsync(CancellationToken ct)
        {
            await using VmConnection c = await vm.ConnectAsync(DyingPort, ct);
            // More than the server reads, or it would end in order.
            c.WriteAsync(new byte[1_000_000], ct).AsTask().ObserveFault();
            try
            {
                int n = await c.ReadAsync(new byte[1], ct);
                throw new ChaosException($"Call {id}: a reset gave a read of {n} bytes.");
            }
            catch (IOException) { }
        }

        private async Task LeaveAsync(CancellationToken ct)
        {
            await using VmConnection c = await vm.ConnectAsync(EchoPort, ct);
            WriteAsync(c, ct).ObserveFault();
            await c.ReadExactlyAsync(new byte[random.Next(Math.Min(_count, 1000))], ct);
        }

        private async Task HostCommandAsync(CancellationToken ct)
        {
            ExecResult r = await ShellAsync(
                $$"""
                in=/tmp/in-{{id}} out=/tmp/out-{{id}}
                head -c {{_count}} /dev/urandom >$in
                if chaos-copy {{id}} <$in >$out && text=$(chaos-text {{_count % 1000}} {{id}}); then
                  cmp $in $out && echo "copied, ${#text}"
                else
                  echo failed
                fi
                rm -f $in $out
                """,
                ct
            );
            if (!connections.HasLost(id) || r.StandardOutput != "failed\n")
                Expect((0, $"copied, {_count % 1000}\n"), (r.ExitCode, r.StandardOutput));
        }

        private async Task EndHostCommandAsync(CancellationToken ct)
        {
            ExecResult r = await ShellAsync($"chaos-endless {id} | head -c 50000 | wc -c", ct);
            if (!connections.HasLost(id))
                Expect("50000\n", r.StandardOutput);
        }

        private async Task KillHostCommandAsync(CancellationToken ct)
        {
            ExecResult r = await ShellAsync(
                $"chaos-wait {id} & sleep 0.0{random.Next(5)}; kill $!; wait $!",
                ct
            );
            if (!connections.HasLost(id))
                Expect(128 + 15, r.ExitCode);
        }

        private Task<ExecResult> ShellAsync(string script, CancellationToken ct) =>
            vm.ExecAsync(["sh", "-c", script.ReplaceLineEndings("\n")], Options, ct);

        /// <summary>Cancels a call at any point: before it is sent, while it starts or while it runs.</summary>
        private async Task CancelAsync(Func<CancellationToken, Task> call, CancellationToken ct)
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
                ct
            );
            stop.CancelAfter(TimeSpan.FromMilliseconds(random.Next(30)));
            try
            {
                await call(stop.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        private async Task WriteAsync(Stream stream, CancellationToken ct)
        {
            ReadOnlyMemory<byte> rest = Pattern.Bytes(id, _count);
            int most = 1 + (int)(id * 7919 % 100_000);
            while (!rest.IsEmpty)
            {
                int n = Math.Min(most, rest.Length);
                await stream.WriteAsync(rest[..n], ct);
                rest = rest[n..];
            }
        }

        private void Expect<T>(T expected, T actual)
        {
            if (!Equals(expected, actual))
                throw new ChaosException($"Call {id}: {actual} instead of {expected}.");
        }
    }
}
