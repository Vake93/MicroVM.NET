using System.Diagnostics;
using System.Net.Sockets;
using System.Reflection;

namespace MicroVM.Agent;

/// <summary>One call per vsock connection; its first frame says which (SPEC section 8, agent protocol).</summary>
[SupportedOSPlatform("linux")]
internal sealed class GuestAgentService(AgentState state)
{
    private static readonly string AgentVersion = typeof(GuestAgentService)
        .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion
        ?? "0";

    /// <summary>The host closes a connection once it has the reply. Closing it first could lose the reply.</summary>
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(Socket socket)
    {
        FrameStream frames = new(new SocketStream(socket));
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

    private async Task DispatchAsync(Frame first, FrameStream frames)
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
            case FrameType.Connect:
                ThrowIfNotReady();
                using (ConnectCall call = new(frames, state))
                    await call.RunAsync(Frames.ReadUInt(first.Payload)).ConfigureAwait(false);
                break;
            case FrameType.ReadFile:
                await CopyFileAsync(FileHelper.Arguments(Frames.ReadString(first.Payload)), frames)
                    .ConfigureAwait(false);
                break;
            case FrameType.WriteFile:
                await CopyFileAsync(FileHelper.Arguments(WriteFile.Decode(first.Payload)), frames)
                    .ConfigureAwait(false);
                break;
            case FrameType.Shutdown:
                await ShutdownAsync(Frames.ReadUInt(first.Payload), frames).ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException($"A call can't start with frame type {first.Type}.");
        }
    }

    private async Task ShutdownAsync(uint graceMs, FrameStream frames)
    {
        try
        {
            await frames
                .WriteAsync(Frames.Empty(FrameType.ShutdownStarted), CancellationToken.None)
                .ConfigureAwait(false);
            // The host closes the connection once it has the reply; then the power may go.
            await WaitForCloseAsync(frames, TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        }
        finally
        {
            state.BeginShutdown(TimeSpan.FromMilliseconds(graceMs)); // also when the host didn't wait for the reply
        }
    }

    /// <summary>Sends the call's Error frame, if the host is still there.</summary>
    private static async Task ReportFailureAsync(FrameStream frames, Exception e)
    {
        // A refusal carries its own message. Anything else is unexpected: send it in full, so it can be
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

    /// <summary>
    /// The host closed the connection or can no longer be reached. Any other IOException is about a guest file, and the
    /// host should hear of it.
    /// </summary>
    public static bool IsGone(Exception e) =>
        e is SocketException or EndOfStreamException or ObjectDisposedException;

    /// <summary>
    /// The host sent a frame it shouldn't have, in the middle of a call. That ends the call without an answer, so the
    /// reason goes to the console (<see cref="ReportFailureAsync"/> is for a call's first frame).
    /// </summary>
    public static void LogBrokenProtocol(InvalidDataException e) =>
        Native.WriteConsole($"microvm-agent: ending a call: {e.Message}\n");

    private static async Task WaitForCloseAsync(FrameStream frames, TimeSpan atMost)
    {
        using CancellationTokenSource timeout = new(atMost);
        try
        {
            await frames.ReadAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e)
            when (IsGone(e) || e is OperationCanceledException or InvalidDataException) { }
    }

    private ConfigureResponse Configure(byte[] payload)
    {
        uint version = ConfigureRequest.ReadVersion(payload);
        if (version != AgentProtocol.Version)
            throw new AgentException(
                $"Agent protocol mismatch: the host speaks version {version}, this agent speaks {AgentProtocol.Version}. Use the agent from the same release as the library."
            );
        ConfigureRequest request = ConfigureRequest.Decode(payload);
        state.Configure(() => GuestSetup.Apply(request));
        return new ConfigureResponse(AgentProtocol.Version, AgentVersion);
    }

    private void ThrowIfNotReady()
    {
        if (!state.IsConfigured)
            throw new AgentException("Configure must come first.");
        if (state.IsShuttingDown)
            throw new AgentException("The VM is shutting down.");
    }

    private async Task ExecAsync(ExecStart start, FrameStream frames)
    {
        ThrowIfNotReady();
        Validate(start);

        state.CallStarted();
        PseudoTerminal? terminal = null;
        string? specFile = null;
        try
        {
            if (start.Terminal is { } size)
                terminal = PseudoTerminal.Open(Launcher.Root, size.Columns, size.Rows);
            specFile = ToLaunchSpec(start, terminal?.SlavePath ?? "").Save();
            using StartPipe startPipe = StartPipe.Create();
            using ExecCall call = new(frames, terminal);
            await call.RunAsync(OwnStartInfo(LaunchSpec.Flag, specFile, startPipe.Path), startPipe)
                .ConfigureAwait(false);
        }
        finally
        {
            terminal?.Dispose();
            if (specFile is not null)
                File.Delete(specFile); // the launcher deleted it, unless it never got that far
            state.CallEnded();
        }
    }

    /// <summary>The file's content goes over the helper's standard streams, so the rest is as for a command.</summary>
    private async Task CopyFileAsync(string[] helperArguments, FrameStream frames)
    {
        ThrowIfNotReady();
        string path = helperArguments[1];
        if (!path.StartsWith('/'))
            throw new AgentException("The path isn't absolute.");
        if (helperArguments.Any(a => a.Contains('\0', StringComparison.Ordinal)))
            throw new AgentException("The path or the owner contains a NUL.");

        state.CallStarted();
        try
        {
            using ExecCall call = new(frames, terminal: null);
            await call.RunAsync(OwnStartInfo(helperArguments)).ConfigureAwait(false);
        }
        finally
        {
            state.CallEnded();
        }
    }

    private static LaunchSpec ToLaunchSpec(ExecStart start, string terminalPath) =>
        new(
            start.User,
            start.Cwd,
            terminalPath,
            [.. start.Env.Select(kv => kv.Key + "=" + kv.Value)],
            [.. start.Argv]
        );

    /// <summary>This binary again, in the mode that the first argument picks.</summary>
    private static ProcessStartInfo OwnStartInfo(params ReadOnlySpan<string> arguments)
    {
        ProcessStartInfo psi = new("/init")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
        };
        foreach (string argument in arguments)
            psi.ArgumentList.Add(argument);
        psi.Environment.Clear(); // nothing of ours, and nothing of the target's, reaches the launcher's runtime
        // A faster start for it: no reading of CPU cache sizes, and no thread for the GC. The target doesn't get these.
        psi.Environment["DOTNET_GCgen0size"] = "400000"; // hexadecimal: 4 MB
        psi.Environment["DOTNET_gcConcurrent"] = "0";
        return psi;
    }

    private static void Validate(ExecStart start)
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
}
