using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;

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

/// <summary>One call per vsock connection; its first frame says which (SPEC section 8, agent protocol).</summary>
[SupportedOSPlatform("linux")]
internal sealed class GuestAgentService(AgentState state)
{
    static readonly string AgentVersion = typeof(GuestAgentService)
        .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion
        ?? "0";

    public async Task HandleAsync(Socket socket)
    {
        FrameStream frames = new(new VsockStream(socket));
        await using (frames.ConfigureAwait(false))
        {
            try
            {
                if (
                    await frames.ReadAsync(CancellationToken.None).ConfigureAwait(false)
                    is not { } first
                )
                    return;
                switch (first.Type)
                {
                    case FrameType.Configure:
                        ConfigureResponse response = await Configure(first.Payload)
                            .ConfigureAwait(false);
                        await frames
                            .WriteAsync(response.Encode(), CancellationToken.None)
                            .ConfigureAwait(false);
                        break;
                    case FrameType.Exec:
                        await ExecAsync(ExecStart.Decode(first.Payload), frames)
                            .ConfigureAwait(false);
                        break;
                    case FrameType.Shutdown:
                        uint graceMs = Frames.ReadUInt(first.Payload);
                        await frames
                            .WriteAsync(
                                Frames.Empty(FrameType.ShutdownStarted),
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                        state.BeginShutdown(TimeSpan.FromMilliseconds(graceMs));
                        break;
                    default:
                        throw new InvalidDataException(
                            $"A call can't start with frame type {first.Type}."
                        );
                }
            }
            catch (Exception e) when (IsGone(e)) { }
            catch (Exception e)
            {
                // A refusal carries its own message. Anything else is an agent bug: send it in full, so it can be
                // diagnosed from the host, the only peer that can connect.
                bool refusal = e is AgentException or InvalidDataException;
                string message = refusal ? e.Message : "Agent error: " + e;
                if (!refusal)
                    Native.WriteConsole($"microvm-agent: {message}\n"); // in VmFailedException.ConsoleTail too
                try
                {
                    await frames
                        .WriteAsync(Frames.Error(message), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception w) when (IsGone(w)) { }
            }
        }
    }

    /// <summary>The host closed the connection or can no longer be reached.</summary>
    static bool IsGone(Exception e) =>
        e is IOException or SocketException or ObjectDisposedException;

    Task<ConfigureResponse> Configure(byte[] payload)
    {
        uint version = ConfigureRequest.ReadVersion(payload);
        if (version != AgentProtocol.Version)
            throw new AgentException(
                $"Agent protocol mismatch: the host speaks version {version}, this agent speaks {AgentProtocol.Version}. Use the agent from the same release as the library."
            );
        ConfigureRequest request = ConfigureRequest.Decode(payload);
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
            return new ConfigureResponse(AgentProtocol.Version, AgentVersion);
        });
    }

    async Task ExecAsync(ExecStart start, FrameStream frames)
    {
        if (!state.IsConfigured)
            throw new AgentException("Exec before Configure.");
        if (state.IsShuttingDown)
            throw new AgentException("The VM is shutting down.");
        if (start.Argv.Count == 0 || start.Argv[0].Length == 0)
            throw new AgentException("argv is empty.");
        foreach (KeyValuePair<string, string> kv in start.Env)
            if (
                kv.Key.Length == 0
                || kv.Key.Contains('=', StringComparison.Ordinal)
                || kv.Key.Contains('\0', StringComparison.Ordinal)
                || kv.Value.Contains('\0', StringComparison.Ordinal)
            )
                throw new AgentException($"Invalid environment variable name '{kv.Key}'."); // never echo values

        PseudoTerminal? terminal = null;
        if (start.Terminal is { } size)
        {
            if (size.Columns == 0 || size.Rows == 0)
                throw new AgentException("The terminal size must be positive.");
            terminal = PseudoTerminal.Open(Launcher.Root, size.Columns, size.Rows);
        }
        using CancellationTokenSource hostGone = new();
        ExecOutput output = new(frames, hostGone.Token);
        try
        {
            await RunAsync(start, terminal, frames, output, hostGone).ConfigureAwait(false);
        }
        finally
        {
            await output.FinishAsync().ConfigureAwait(false);
            terminal?.Dispose();
        }
    }

    async Task RunAsync(
        ExecStart start,
        PseudoTerminal? terminal,
        FrameStream frames,
        ExecOutput output,
        CancellationTokenSource hostGone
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
            await output
                .SendLastAsync(
                    new Exited(125, "Could not start the launcher: " + e.Message).Encode()
                )
                .ConfigureAwait(false);
            return;
        }

        CancellationToken ct = hostGone.Token;
        using CancellationTokenSource stopInput = new();
        using CancellationTokenSource stopTerminal = new();
        Task? input = null;
        Task terminalOutput = Task.CompletedTask;
        try
        {
            await output.SendAsync(Frames.Int(FrameType.Started, process.Id)).ConfigureAwait(false);
            Task stdout = PumpAsync(
                process.StandardOutput.BaseStream,
                FrameType.Stdout,
                output,
                ct
            );
            Task stderr = PumpAsync(process.StandardError.BaseStream, FrameType.Stderr, output, ct);
            // With a terminal, the pipes carry only the launcher's own errors, from before it switched to the terminal.
            if (terminal is not null)
                terminalOutput = PumpTerminal(terminal, output, stopTerminal.Token);
            input = ReadInputAsync(frames, process, terminal, hostGone, stopInput.Token);

            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The host closed the connection before the exit: kill the whole group (SPEC section 5, cancellation).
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
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }

            await output
                .SendLastAsync(new Exited(process.ExitCode, "").Encode())
                .ConfigureAwait(false);
        }
        finally
        {
            await stopInput.CancelAsync().ConfigureAwait(false);
            if (input is not null)
                await input.ConfigureAwait(false); // swallows its own cancellation and I/O errors
            // Before the caller closes the terminal: the pump polls it.
            await stopTerminal.CancelAsync().ConfigureAwait(false);
            await terminalOutput.ConfigureAwait(false);
            process.Dispose(); // closes our ends of the pipes, which ends the pumps
        }
    }

    /// <summary>Terminal output, as stdout. Ends when every slave is closed, or soon after <paramref name="stop"/>.</summary>
    static Task PumpTerminal(PseudoTerminal terminal, ExecOutput output, CancellationToken stop) =>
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
                            output
                                .SendAsync(Frames.Data(FrameType.Stdout, buf.AsSpan(0, n)))
                                .GetAwaiter()
                                .GetResult();
                    }
                }
                catch (Exception e)
                    when (IsGone(e) || e is OperationCanceledException or AgentException) { }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    static async Task PumpAsync(
        Stream from,
        FrameType type,
        ExecOutput output,
        CancellationToken ct
    )
    {
        byte[] buf = new byte[AgentProtocol.MaxChunk];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                await output.SendAsync(Frames.Data(type, buf.AsSpan(0, n))).ConfigureAwait(false);
        }
        catch (Exception e)
            when (IsGone(e) || e is OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>
    /// The host's frames after the start. The connection ending here, or failing, means the host is gone: that cancels
    /// <paramref name="hostGone"/>, which kills the process.
    /// </summary>
    static async Task ReadInputAsync(
        FrameStream frames,
        Process process,
        PseudoTerminal? terminal,
        CancellationTokenSource hostGone,
        CancellationToken stop
    )
    {
        Stream stdin = process.StandardInput.BaseStream;
        bool stdinOpen = true;
        try
        {
            while (await frames.ReadAsync(stop).ConfigureAwait(false) is { } f)
            {
                try
                {
                    switch (f.Type)
                    {
                        // Keystrokes. The line discipline turns Ctrl+C into SIGINT for the foreground job.
                        case FrameType.Stdin when terminal is not null:
                            terminal.Write(f.Payload);
                            break;
                        case FrameType.CloseStdin when terminal is not null:
                            terminal.Write([0x04]); // Ctrl+D: end of input at the start of a line
                            break;
                        case FrameType.Resize when terminal is not null:
                            TerminalSize size = TerminalSize.Decode(f.Payload);
                            terminal.Resize(size.Columns, size.Rows);
                            break;
                        case FrameType.Stdin when stdinOpen:
                            try
                            {
                                await stdin.WriteAsync(f.Payload, stop).ConfigureAwait(false);
                                await stdin.FlushAsync(stop).ConfigureAwait(false);
                            }
                            catch (IOException)
                            {
                                stdinOpen = false; // the process closed its stdin or exited
                            }
                            break;
                        case FrameType.CloseStdin when stdinOpen:
                            stdinOpen = false;
                            stdin.Close();
                            break;
                        case FrameType.Signal:
                            Native.SignalGroup(process.Id, Frames.ReadInt(f.Payload));
                            break;
                        case FrameType.Stdin or FrameType.CloseStdin or FrameType.Resize:
                            break; // stdin already closed, or no terminal
                        default:
                            throw new InvalidDataException(
                                $"Unexpected frame type {f.Type} in an Exec call."
                            );
                    }
                }
                catch (AgentException) { } // the terminal is going away with its process
            }
            await hostGone.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e)
            when (IsGone(e) || e is InvalidDataException or OperationCanceledException)
        {
            await hostGone.CancelAsync().ConfigureAwait(false);
        }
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
            throw new AgentException($"clock_settime: {Native.ErrnoText(Native.Errno)}");
    }

    /// <summary>Lets images that run as a non-root user use /dev/kvm. The image's /dev is the same devtmpfs.</summary>
    static void OpenKvm()
    {
        const string Kvm = "/dev/kvm";
        if (!File.Exists(Kvm))
            throw new AgentException(
                "Nested virtualization was requested, but the guest kernel has no /dev/kvm (VT-x or AMD-V not exposed to the guest?)."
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
            throw new AgentException($"Invalid hostname '{name}'.");
        fixed (byte* p = bytes)
        {
            if (Native.sethostname(p, (nuint)bytes.Length) != 0)
                throw new AgentException($"sethostname: {Native.ErrnoText(Native.Errno)}");
        }
    }
}

/// <summary>An Exec call's frames to the host. <c>Exited</c> is the last: nothing is sent after it.</summary>
internal sealed class ExecOutput(FrameStream frames, CancellationToken hostGone)
{
    readonly SemaphoreSlim _gate = new(1, 1);
    bool _finished;

    public Task SendAsync(ReadOnlyMemory<byte> frame) => SendAsync(frame, last: false);

    public Task SendLastAsync(ReadOnlyMemory<byte> frame) => SendAsync(frame, last: true);

    async Task SendAsync(ReadOnlyMemory<byte> frame, bool last)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_finished)
                return;
            _finished = last;
            await frames.WriteAsync(frame, hostGone).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops further output, for pumps still running when the call ends.</summary>
    public async Task FinishAsync()
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _finished = true;
        _gate.Release();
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
