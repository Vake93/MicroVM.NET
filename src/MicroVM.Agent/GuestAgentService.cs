using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;

namespace MicroVM.Agent;

/// <summary>State shared by all calls: configuration, the calls in progress and shutdown.</summary>
[SupportedOSPlatform("linux")]
internal sealed class AgentState
{
    int _configureStarted;
    volatile bool _configured;
    int _shuttingDown;
    int _activeExecs;

    public bool IsConfigured => _configured;

    /// <summary>Runs <paramref name="configure"/>, once in the VM's life.</summary>
    public void Configure(Action configure)
    {
        if (Interlocked.Exchange(ref _configureStarted, 1) != 0)
            throw new AgentException("Configure was already sent.");
        configure();
        _configured = true;
    }

    public bool IsShuttingDown => Volatile.Read(ref _shuttingDown) == 1;

    public void ExecStarted() => Interlocked.Increment(ref _activeExecs);

    public void ExecEnded() => Interlocked.Decrement(ref _activeExecs);

    /// <summary>SIGTERM everything, wait for the grace period, SIGKILL, sync, power off. Runs once.</summary>
    public void BeginShutdown(TimeSpan grace)
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                Native.kill(-1, Native.SIGTERM); // from PID 1: every process except init
                Stopwatch deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < grace && ProcFs.CountUserProcesses() > 0)
                    await Task.Delay(5).ConfigureAwait(false);
                Native.kill(-1, Native.SIGKILL);
                // Let Exec calls report their exits; each ends once the host has read its exit.
                deadline.Restart();
                while (deadline.ElapsedMilliseconds < 100 && Volatile.Read(ref _activeExecs) > 0)
                    await Task.Delay(2).ConfigureAwait(false);
            }
            finally
            {
                PowerOff();
            }
        });
    }

    public static void PowerOff()
    {
        GuestShares.UnmountAll();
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

    /// <summary>The host closes a connection once it has the reply. Closing it first could lose the reply.</summary>
    static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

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
                await DispatchAsync(first, frames).ConfigureAwait(false);
            }
            catch (Exception e) when (IsGone(e)) { }
            catch (Exception e)
            {
                await ReportFailureAsync(frames, e).ConfigureAwait(false);
            }
        }
    }

    async Task DispatchAsync(Frame first, FrameStream frames)
    {
        switch (first.Type)
        {
            case FrameType.Configure:
                await frames
                    .WriteAsync(Configure(first.Payload).Encode(), CancellationToken.None)
                    .ConfigureAwait(false);
                await WaitForCloseAsync(frames, ReplyTimeout).ConfigureAwait(false);
                break;
            case FrameType.Exec:
                await ExecAsync(ExecStart.Decode(first.Payload), frames).ConfigureAwait(false);
                break;
            case FrameType.Shutdown:
                await ShutdownAsync(Frames.ReadUInt(first.Payload), frames).ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException($"A call can't start with frame type {first.Type}.");
        }
    }

    async Task ShutdownAsync(uint graceMs, FrameStream frames)
    {
        await frames
            .WriteAsync(Frames.Empty(FrameType.ShutdownStarted), CancellationToken.None)
            .ConfigureAwait(false);
        // The host closes the connection once it has the reply; then the power may go.
        await WaitForCloseAsync(frames, TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        state.BeginShutdown(TimeSpan.FromMilliseconds(graceMs));
    }

    /// <summary>Sends the call's Error frame, if the host is still there.</summary>
    static async Task ReportFailureAsync(FrameStream frames, Exception e)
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
        catch (Exception w) when (IsGone(w))
        {
            return;
        }
        await WaitForCloseAsync(frames, ReplyTimeout).ConfigureAwait(false);
    }

    /// <summary>The host closed the connection or can no longer be reached.</summary>
    public static bool IsGone(Exception e) =>
        e is IOException or SocketException or ObjectDisposedException;

    static async Task WaitForCloseAsync(FrameStream frames, TimeSpan atMost)
    {
        using CancellationTokenSource timeout = new(atMost);
        try
        {
            await frames.ReadAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e)
            when (IsGone(e) || e is OperationCanceledException or InvalidDataException) { }
    }

    ConfigureResponse Configure(byte[] payload)
    {
        uint version = ConfigureRequest.ReadVersion(payload);
        if (version != AgentProtocol.Version)
            throw new AgentException(
                $"Agent protocol mismatch: the host speaks version {version}, this agent speaks {AgentProtocol.Version}. Use the agent from the same release as the library."
            );
        ConfigureRequest request = ConfigureRequest.Decode(payload);
        state.Configure(() =>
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
        });
        return new ConfigureResponse(AgentProtocol.Version, AgentVersion);
    }

    async Task ExecAsync(ExecStart start, FrameStream frames)
    {
        if (!state.IsConfigured)
            throw new AgentException("Exec before Configure.");
        if (state.IsShuttingDown)
            throw new AgentException("The VM is shutting down.");
        Validate(start);

        state.ExecStarted();
        PseudoTerminal? terminal = null;
        string? specFile = null;
        try
        {
            if (start.Terminal is { } size)
                terminal = PseudoTerminal.Open(Launcher.Root, size.Columns, size.Rows);
            specFile = ToLaunchSpec(start, terminal?.SlavePath ?? "").Save();
            using ExecCall call = new(frames, terminal);
            await call.RunAsync(LauncherStartInfo(specFile)).ConfigureAwait(false);
        }
        finally
        {
            terminal?.Dispose();
            if (specFile is not null)
                File.Delete(specFile); // the launcher deleted it, unless it never got that far
            state.ExecEnded();
        }
    }

    static LaunchSpec ToLaunchSpec(ExecStart start, string terminalPath) =>
        new(
            start.User,
            start.Cwd,
            terminalPath,
            [.. start.Env.Select(kv => kv.Key + "=" + kv.Value)],
            [.. start.Argv]
        );

    /// <summary>This binary again, in launcher mode.</summary>
    static ProcessStartInfo LauncherStartInfo(string specFile)
    {
        ProcessStartInfo psi = new("/init")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
            ArgumentList = { LaunchSpec.Flag, specFile },
        };
        psi.Environment.Clear(); // nothing of ours, and nothing of the target's, reaches the launcher's runtime
        return psi;
    }

    static void Validate(ExecStart start)
    {
        if (start.Argv.Count == 0 || start.Argv[0].Length == 0)
            throw new AgentException("argv is empty.");
        if (start.Argv.Append(start.User).Append(start.Cwd).Any(HasNul))
            throw new AgentException("An argument, the user or the directory contains a NUL.");
        foreach (KeyValuePair<string, string> kv in start.Env)
            if (
                kv.Key.Length == 0
                || kv.Key.Contains('=', StringComparison.Ordinal)
                || HasNul(kv.Key)
                || HasNul(kv.Value)
            )
                throw new AgentException($"Invalid environment variable name '{kv.Key}'."); // never echo values
        if (start.Terminal is { } size && (size.Columns == 0 || size.Rows == 0))
            throw new AgentException("The terminal size must be positive.");

        static bool HasNul(string s) => s.Contains('\0', StringComparison.Ordinal);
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
