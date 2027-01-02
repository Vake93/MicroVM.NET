using System.Net.Sockets;
using System.Reflection;

namespace MicroVM.Agent;

/// <summary>One call at a time per vsock connection; its first frame says which (SPEC section 8, agent protocol).</summary>
[SupportedOSPlatform("linux")]
internal sealed class GuestAgentService(AgentState state)
{
    private static readonly string AgentVersion = typeof(GuestAgentService)
        .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion
        ?? "0";

    /// <summary>The host closes a connection once it has the reply. Closing it first could lose the reply.</summary>
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

    private readonly HelperPool _helpers = new();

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

    public async Task HandleAsync(Socket socket)
    {
        FrameStream? frames = new(new SocketStream(socket));
        Frame? first = null;
        while (frames is not null)
        {
            FrameStream? next = null;
            await using (frames.ConfigureAwait(false))
            {
                try
                {
                    first ??= await frames.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                    if (first is { } call)
                        first = await DispatchAsync(call, frames).ConfigureAwait(false);
                    // The host is already waiting for that call, so a late write of the last one mustn't end the connection.
                    if (first is not null)
                        next = await frames.NextAsync(ReplyTimeout).ConfigureAwait(false);
                }
                catch (Exception e) when (IsGone(e)) { }
                catch (Exception e)
                {
                    await ReportFailureAsync(frames, e).ConfigureAwait(false);
                }
            }
            frames = next;
        }
    }

    /// <summary>Has helpers ready for the first commands.</summary>
    public void PrepareHelpers() => _helpers.Refill();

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

    private static LaunchSpec ToLaunchSpec(ExecStart start, string terminalPath) =>
        new(
            start.User,
            start.Cwd,
            terminalPath,
            [.. start.Env.Select(kv => kv.Key + "=" + kv.Value)],
            [.. start.Argv]
        );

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

    /// <summary>One call. Returns the first frame of the host's next one, or null if the connection has ended.</summary>
    private async Task<Frame?> DispatchAsync(Frame first, FrameStream frames)
    {
        switch (first.Type)
        {
            case FrameType.Configure:
                await frames
                    .WriteAsync(Configure(first.Payload).Encode(), CancellationToken.None)
                    .ConfigureAwait(false);
                return await frames.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            case FrameType.Exec:
                return await ExecAsync(ExecStart.Decode(first.Payload), frames)
                    .ConfigureAwait(false);
            case FrameType.Connect:
                ThrowIfNotReady();
                return await new ConnectCall(frames, state)
                    .RunAsync(Frames.ReadUInt(first.Payload))
                    .ConfigureAwait(false);
            case FrameType.ReadFile:
                return await CopyFileAsync(first, Frames.ReadString(first.Payload), frames)
                    .ConfigureAwait(false);
            case FrameType.WriteFile:
                return await CopyFileAsync(first, WriteFile.Decode(first.Payload).Path, frames)
                    .ConfigureAwait(false);
            case FrameType.Shutdown:
                await ShutdownAsync(Frames.ReadUInt(first.Payload), frames).ConfigureAwait(false);
                return null;
            default:
                throw new InvalidDataException($"A call can't start with frame type {first.Type}.");
        }
    }

    private async Task ShutdownAsync(uint graceMs, FrameStream frames)
    {
        try
        {
            _helpers.Stop();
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

    private async Task<Frame?> ExecAsync(ExecStart start, FrameStream frames)
    {
        ThrowIfNotReady();
        Validate(start);

        state.CallStarted();
        PseudoTerminal? terminal = null;
        string? noTerminal = null;
        try
        {
            try
            {
                if (start.Terminal is { } size)
                    terminal = PseudoTerminal.Open(Launcher.Root, size.Columns, size.Rows);
            }
            catch (AgentException e)
            {
                noTerminal = e.Message;
            }
            using ExecCall call = new(frames, terminal);
            return noTerminal is null
                ? await call.RunAsync(_helpers, ToLaunchSpec(start, terminal?.SlavePath ?? ""))
                    .ConfigureAwait(false)
                : await call.RefuseAsync(noTerminal).ConfigureAwait(false);
        }
        finally
        {
            terminal?.Dispose();
            state.CallEnded();
        }
    }

    private async Task<Frame?> CopyFileAsync(Frame first, string path, FrameStream frames)
    {
        ThrowIfNotReady();
        if (!path.StartsWith('/'))
            throw new AgentException("The path isn't absolute.");

        state.CallStarted();
        try
        {
            using FileCall call = new(frames);
            return await call.RunAsync(_helpers, first).ConfigureAwait(false);
        }
        finally
        {
            state.CallEnded();
        }
    }
}
