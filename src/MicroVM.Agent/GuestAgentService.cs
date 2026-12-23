using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Google.Protobuf;

namespace MicroVM.Agent;

/// <summary>State shared by all calls: configuration and shutdown.</summary>
[SupportedOSPlatform("linux")]
internal sealed class AgentState
{
    Task<ConfigureResponse>? _configure;
    int _shuttingDown;

    public bool IsConfigured => Volatile.Read(ref _configure) is { IsCompletedSuccessfully: true };

    /// <summary>
    /// Runs <paramref name="configure"/> on the first call only. Later calls get the first call's result or failure: the
    /// host retries a call that missed its deadline, and that retry must not fail because the first one finished late.
    /// </summary>
    public Task<ConfigureResponse> ConfigureOnce(Func<ConfigureResponse> configure)
    {
        TaskCompletionSource<ConfigureResponse> mine = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Task<ConfigureResponse>? first = Interlocked.CompareExchange(
            ref _configure,
            mine.Task,
            null
        );
        if (first is not null)
            return first;
        try
        {
            mine.SetResult(configure());
        }
        catch (Exception e)
        {
            mine.SetException(e);
        }
        return mine.Task;
    }

    public bool IsShuttingDown => Volatile.Read(ref _shuttingDown) == 1;

    /// <summary>SIGTERM everything, wait for the grace period, SIGKILL, sync, power off. Runs once.</summary>
    public void BeginShutdown(TimeSpan grace)
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(50).ConfigureAwait(false); // let the Shutdown reply go out first
                Native.kill(-1, Native.SIGTERM); // from PID 1: every process except init
                Stopwatch deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < grace && ProcFs.CountUserProcesses() > 0)
                    await Task.Delay(20).ConfigureAwait(false);
                Native.kill(-1, Native.SIGKILL);
                await Task.Delay(100).ConfigureAwait(false); // let Exec calls report their exits
            }
            finally
            {
                PowerOff();
            }
        });
    }

    public static void PowerOff()
    {
        GuestShares.UnmountAll(); // SPEC section 8: unmount shares, sync, power off
        Native.sync();
        Native.reboot(Native.RB_POWER_OFF);
    }
}

[SupportedOSPlatform("linux")]
internal sealed class GuestAgentService(AgentState state) : GuestAgent.GuestAgentBase
{
    static readonly string AgentVersion = typeof(GuestAgentService)
        .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion
        ?? "0";

    public override Task<ConfigureResponse> Configure(
        ConfigureRequest request,
        ServerCallContext context
    )
    {
        if (request.ProtocolVersion != AgentProtocol.Version)
            throw new RpcException(
                new Status(
                    StatusCode.FailedPrecondition,
                    $"Agent protocol mismatch: the host speaks version {request.ProtocolVersion}, this agent speaks {AgentProtocol.Version}. Use the agent from the same release as the library."
                )
            );
        // A repeat is the host retrying the same request after a deadline: it gets the first call's outcome.
        return state.ConfigureOnce(() =>
        {
            if (request.UnixTimeNanos > 0)
                SetClock(request.UnixTimeNanos);
            if (request.Hostname.Length > 0)
                SetHostname(request.Hostname);
            if (request.Kvm)
                OpenKvm();
            GuestNetworkSetup.Configure(request.Network, request.Hostname, Launcher.Root);
            // After the /etc files, so a share mounted over /etc shows the caller's files, not ours.
            GuestShares.Mount(request.Mounts, Launcher.Root);
            return new ConfigureResponse
            {
                ProtocolVersion = AgentProtocol.Version,
                AgentVersion = AgentVersion,
            };
        });
    }

    public override Task<ShutdownResponse> Shutdown(
        ShutdownRequest request,
        ServerCallContext context
    )
    {
        state.BeginShutdown(TimeSpan.FromMilliseconds(request.GracePeriodMs));
        return Task.FromResult(new ShutdownResponse());
    }

    public override async Task Exec(
        IAsyncStreamReader<ExecInput> requests,
        IServerStreamWriter<ExecOutput> responses,
        ServerCallContext context
    )
    {
        if (!state.IsConfigured)
            throw new RpcException(
                new Status(StatusCode.FailedPrecondition, "Exec before Configure.")
            );
        if (state.IsShuttingDown)
            throw new RpcException(new Status(StatusCode.Unavailable, "The VM is shutting down."));
        CancellationToken ct = context.CancellationToken;

        if (
            !await requests.MoveNext(ct).ConfigureAwait(false)
            || requests.Current.InputCase != ExecInput.InputOneofCase.Start
        )
            throw new RpcException(
                new Status(StatusCode.InvalidArgument, "The first Exec message must be 'start'.")
            );
        ExecStart start = requests.Current.Start;
        if (start.Argv.Count == 0 || start.Argv[0].Length == 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "argv is empty."));
        foreach (KeyValuePair<string, string> kv in start.Env)
            if (
                kv.Key.Length == 0
                || kv.Key.Contains('=', StringComparison.Ordinal)
                || kv.Key.Contains('\0', StringComparison.Ordinal)
                || kv.Value.Contains('\0', StringComparison.Ordinal)
            )
                throw new RpcException(
                    new Status(
                        StatusCode.InvalidArgument,
                        $"Invalid environment variable name '{kv.Key}'."
                    )
                ); // never echo values

        SemaphoreSlim output = new(1, 1);
        bool finished = false; // under output: nothing may be written after the handler returns
        async Task SendAsync(ExecOutput message)
        {
            await output.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (finished)
                    return;
                await responses.WriteAsync(message, ct).ConfigureAwait(false);
            }
            finally
            {
                output.Release();
            }
        }

        PseudoTerminal? terminal = null;
        if (start.Terminal is { } size)
        {
            if (size.Columns == 0 || size.Rows == 0)
                throw new RpcException(
                    new Status(StatusCode.InvalidArgument, "The terminal size must be positive.")
                );
            terminal = PseudoTerminal.Open(Launcher.Root, size.Columns, size.Rows);
        }
        try
        {
            await RunAsync(start, terminal, requests, SendAsync, ct).ConfigureAwait(false);
        }
        finally
        {
            await output.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            finished = true;
            output.Release();
            terminal?.Dispose();
        }
    }

    async Task RunAsync(
        ExecStart start,
        PseudoTerminal? terminal,
        IAsyncStreamReader<ExecInput> requests,
        Func<ExecOutput, Task> SendAsync,
        CancellationToken ct
    )
    {
        LaunchSpec spec = new(
            start.User,
            start.Cwd,
            terminal?.SlavePath ?? "",
            [.. start.Env.Select(kv => kv.Key + "=" + kv.Value)],
            [.. start.Argv]
        );
        ProcessStartInfo psi = new("/init")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
        };
        psi.Environment.Clear(); // nothing of ours, and nothing of the target's, reaches the launcher's runtime
        foreach (string a in spec.ToArguments())
            psi.ArgumentList.Add(a);

        Process process;
        try
        {
            process = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            await SendAsync(
                    new ExecOutput
                    {
                        Exited = new Exited
                        {
                            ExitCode = 125,
                            Error = "Could not start the launcher: " + e.Message,
                        },
                    }
                )
                .ConfigureAwait(false);
            return;
        }

        // The input reader must finish before this handler returns: Kestrel reuses HTTP/2 streams, and a read still
        // pending on a finished call fails the next call on the recycled stream ("Reading is already in progress").
        using CancellationTokenSource inputCts = CancellationTokenSource.CreateLinkedTokenSource(
            ct
        );
        using CancellationTokenSource stopTerminal = new();
        Task? input = null;
        Task terminalOutput = Task.CompletedTask;
        try
        {
            await SendAsync(new ExecOutput { Started = new Started { Pid = process.Id } })
                .ConfigureAwait(false);
            Task stdout = PumpAsync(
                process.StandardOutput.BaseStream,
                isStdout: true,
                SendAsync,
                ct
            );
            Task stderr = PumpAsync(
                process.StandardError.BaseStream,
                isStdout: false,
                SendAsync,
                ct
            );
            // With a terminal, the pipes carry only the launcher's own errors, from before it switched to the terminal.
            if (terminal is not null)
                terminalOutput = PumpTerminal(terminal, SendAsync, stopTerminal.Token);
            input = ReadInputAsync(requests, process, terminal, inputCts.Token);

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The host cancelled the call or went away: kill the whole group (SPEC section 5, cancellation).
                Native.SignalGroup(process.Id, Native.SIGKILL);
                return;
            }
            terminal?.ReleaseSlave();

            // Output can still be in the pipes. Background children may keep them open forever, so don't wait long.
            try
            {
                await Task.WhenAll(stdout, stderr, terminalOutput)
                    .WaitAsync(TimeSpan.FromSeconds(2), ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException) { }
            catch (Exception e)
                when (e is IOException or RpcException or OperationCanceledException) { }

            await SendAsync(new ExecOutput { Exited = new Exited { ExitCode = process.ExitCode } })
                .ConfigureAwait(false);
        }
        finally
        {
            await inputCts.CancelAsync().ConfigureAwait(false);
            if (input is not null)
                await input.ConfigureAwait(false); // swallows its own cancellation and I/O errors
            // Before the caller closes the terminal: the pump polls it.
            await stopTerminal.CancelAsync().ConfigureAwait(false);
            await terminalOutput.ConfigureAwait(false);
            process.Dispose(); // closes our ends of the pipes, which ends the pumps
        }
    }

    /// <summary>Terminal output, as stdout. Ends when every slave is closed, or soon after <paramref name="stop"/>.</summary>
    static Task PumpTerminal(
        PseudoTerminal terminal,
        Func<ExecOutput, Task> send,
        CancellationToken stop
    ) =>
        Task.Factory.StartNew(
            () =>
            {
                byte[] buf = new byte[AgentProtocol.MaxChunk];
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        int n = terminal.Read(buf, timeoutMs: 100);
                        if (n < 0)
                            return;
                        if (n > 0)
                            send(new ExecOutput { Stdout = ByteString.CopyFrom(buf, 0, n) })
                                .GetAwaiter()
                                .GetResult();
                    }
                }
                catch (Exception e)
                    when (e
                            is IOException
                                or RpcException
                                or OperationCanceledException
                                or InvalidOperationException
                    ) { }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    static async Task PumpAsync(
        Stream from,
        bool isStdout,
        Func<ExecOutput, Task> send,
        CancellationToken ct
    )
    {
        byte[] buf = new byte[AgentProtocol.MaxChunk];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                ByteString bytes = ByteString.CopyFrom(buf, 0, n);
                await send(
                        isStdout
                            ? new ExecOutput { Stdout = bytes }
                            : new ExecOutput { Stderr = bytes }
                    )
                    .ConfigureAwait(false);
            }
        }
        catch (Exception e)
            when (e
                    is IOException
                        or ObjectDisposedException
                        or OperationCanceledException
                        or InvalidOperationException
            ) { }
    }

    static async Task ReadInputAsync(
        IAsyncStreamReader<ExecInput> requests,
        Process process,
        PseudoTerminal? terminal,
        CancellationToken ct
    )
    {
        Stream stdin = process.StandardInput.BaseStream;
        bool stdinOpen = true;
        try
        {
            while (await requests.MoveNext(ct).ConfigureAwait(false))
            {
                ExecInput m = requests.Current;
                switch (m.InputCase)
                {
                    // Keystrokes. The line discipline turns Ctrl+C into SIGINT for the foreground job.
                    case ExecInput.InputOneofCase.Stdin when terminal is not null:
                        terminal.Write(m.Stdin.Span);
                        break;
                    case ExecInput.InputOneofCase.CloseStdin when terminal is not null:
                        terminal.Write([0x04]); // Ctrl+D: end of input at the start of a line
                        break;
                    case ExecInput.InputOneofCase.Resize when terminal is not null:
                        terminal.Resize(m.Resize.Columns, m.Resize.Rows);
                        break;
                    case ExecInput.InputOneofCase.Stdin when stdinOpen:
                        try
                        {
                            await stdin.WriteAsync(m.Stdin.Memory, ct).ConfigureAwait(false);
                            await stdin.FlushAsync(ct).ConfigureAwait(false);
                        }
                        catch (IOException)
                        {
                            stdinOpen = false;
                        } // the process closed its stdin or exited
                        break;
                    case ExecInput.InputOneofCase.CloseStdin when stdinOpen:
                        stdinOpen = false;
                        stdin.Close();
                        break;
                    case ExecInput.InputOneofCase.Signal:
                        Native.SignalGroup(process.Id, m.Signal);
                        break;
                }
            }
        }
        catch (Exception e)
            when (e
                    is IOException
                        or RpcException
                        or ObjectDisposedException
                        or OperationCanceledException
                        or InvalidOperationException
            ) { }
        finally
        {
            // The host finished sending: the process sees EOF.
            if (stdinOpen)
                try
                {
                    stdin.Close();
                }
                catch (IOException) { }
        }
    }

    static unsafe void SetClock(long unixNanos)
    {
        Native.Timespec ts = new()
        {
            Seconds = unixNanos / 1_000_000_000,
            Nanoseconds = unixNanos % 1_000_000_000,
        };
        if (Native.clock_settime(Native.CLOCK_REALTIME, &ts) != 0)
            throw new RpcException(
                new Status(StatusCode.Internal, $"clock_settime: {Native.ErrnoText(Native.Errno)}")
            );
    }

    /// <summary>Lets images that run as a non-root user use /dev/kvm. The image's /dev is the same devtmpfs.</summary>
    static void OpenKvm()
    {
        const string Kvm = "/dev/kvm";
        if (!File.Exists(Kvm))
            throw new RpcException(
                new Status(
                    StatusCode.FailedPrecondition,
                    "Nested virtualization was requested, but the guest kernel has no /dev/kvm (VT-x or AMD-V not exposed to the guest?)."
                )
            );
        File.SetUnixFileMode(
            Kvm,
            UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupWrite
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherWrite
        );
    }

    static unsafe void SetHostname(string name)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(name);
        if (bytes.Length > 64 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            throw new RpcException(
                new Status(StatusCode.InvalidArgument, $"Invalid hostname '{name}'.")
            );
        fixed (byte* p = bytes)
        {
            if (Native.sethostname(p, (nuint)bytes.Length) != 0)
                throw new RpcException(
                    new Status(
                        StatusCode.Internal,
                        $"sethostname: {Native.ErrnoText(Native.Errno)}"
                    )
                );
        }
    }
}

/// <summary>Reads /proc. Never waits on or reaps processes.</summary>
[SupportedOSPlatform("linux")]
internal static class ProcFs
{
    /// <summary>Processes other than init and kernel threads (kthreadd, pid 2, and its children).</summary>
    public static int CountUserProcesses()
    {
        int count = 0;
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out int pid) || pid <= 2)
                continue;
            try
            {
                string stat = File.ReadAllText(dir + "/stat");
                int close = stat.LastIndexOf(')');
                string[] fields = stat[(close + 2)..].Split(' ');
                // fields[0] = state, fields[1] = ppid
                if (fields[0] == "Z")
                    continue; // being reaped
                if (fields[1] == "2")
                    continue; // kernel thread
                count++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // exited meanwhile
        }
        return count;
    }
}
