using System.Diagnostics;
using System.Text;
using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// Answers the guest's host commands. The guest can't connect to the host, so this keeps a few connections open to the
/// agent, which gives each to a program that needs one: a call then costs no new connection.
/// </summary>
internal sealed class HostCommandServer(LinuxVm vm, HostCommandCollection commands)
{
    /// <summary>In one VM. Further programs wait for one of these to end.</summary>
    internal const int MaxRunning = 64;

    /// <summary>Connections that wait for a program, so a few that start together don't wait for each other.</summary>
    private const int MaxIdle = 4;

    /// <summary>Before a connection that failed is tried again.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, HostCommand> _commands = commands.ToDictionary(
        c => c.Name,
        StringComparer.Ordinal
    );
    private readonly Lock _gate = new();
    private int _idle;
    private int _running;
    private volatile bool _failing; // reported already

    public IReadOnlyList<string> Names => [.. _commands.Keys];

    /// <summary>Call it once the agent is configured. Goes on until the VM ends.</summary>
    public void Start()
    {
        if (_commands.Count > 0)
            OpenConnections();
    }

    private void OpenConnections()
    {
        int missing;
        lock (_gate)
        {
            missing = Math.Min(MaxIdle, MaxRunning - _running) - _idle;
            _idle += Math.Max(missing, 0);
        }
        for (; missing > 0; missing--)
            _ = ServeAsync();
    }

    /// <summary>One connection: waits for a program, then answers it. Never throws.</summary>
    private async Task ServeAsync()
    {
        bool running = false;
        try
        {
            FrameStream frames = await vm.ConnectAgentAsync(
                    vm.Gone,
                    AgentProtocol.HostCommandVsockPort
                )
                .ConfigureAwait(false);
            await using ConfiguredAsyncDisposable framesScope = frames.ConfigureAwait(false);
            if (await frames.ReadAsync(vm.Gone).ConfigureAwait(false) is not { } first)
                return; // the program ended before it asked for anything
            lock (_gate)
            {
                _idle--;
                _running++;
            }
            running = true;
            _failing = false;
            OpenConnections();
            if (first.Type != FrameType.HostCommand)
                throw new InvalidDataException($"A host command can't start with {first.Type}.");
            HostCommandStart start = HostCommandStart.Decode(first.Payload);
            using HostCommandSession session = new(frames, start, vm.Gone);
            await session.RunAsync(_commands.GetValueOrDefault(start.Name)).ConfigureAwait(false);
        }
        catch (Exception) when (vm.Gone.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (running || !_failing)
                Trace.TraceWarning($"microvm: a host command's connection failed: {e.Message}");
            if (!running)
            {
                _failing = true;
                // It can fail at once and every time, for example while the VM is being disposed.
                await Task.Delay(RetryDelay, vm.Clock, vm.Gone)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (running)
                    _running--;
                else
                    _idle--;
            }
            if (!vm.Gone.IsCancellationRequested)
                OpenConnections();
        }
    }
}

/// <summary>One host command that a program in the guest runs.</summary>
internal sealed class HostCommandSession : IHostCommandCall, IDisposable
{
    /// <summary>For <see cref="ReadInputAsync"/>.</summary>
    private const int MaxInputText = 16 * 1024 * 1024;

    private readonly FrameStream _frames;
    private readonly HostCommandStart _start;
    private readonly CancellationToken _vmGone;

    /// <summary>
    /// For the app's function. Not linked to the VM's own token: that would run the app's callbacks while the VM handles its halt.
    /// </summary>
    private readonly CancellationTokenSource _ended = new();
    private readonly OutputStream _input;
    private int _chunksRead;
    private volatile bool _programGone;
    private volatile bool _returned;

    public HostCommandSession(FrameStream frames, HostCommandStart start, CancellationToken vmGone)
    {
        _frames = frames;
        _start = start;
        _vmGone = vmGone;
        _input = new OutputStream(dropWhenFull: false, InputChunkRead)
        {
            // Not before: a command that doesn't read its input must leave it to the script that runs it.
            BeforeFirstRead = () => AllowInput(AgentProtocol.StdinWindow),
        };
        StandardOutput = new HostCommandOutput(this, FrameType.Stdout);
        StandardError = new HostCommandOutput(this, FrameType.Stderr);
    }

    public string Name => _start.Name;
    public IReadOnlyList<string> Arguments => _start.Arguments;
    public string WorkingDirectory => _start.WorkingDirectory;
    public Stream StandardInput => _input;
    public Stream StandardOutput { get; }
    public Stream StandardError { get; }

    public async Task<string> ReadInputAsync(CancellationToken cancellationToken = default)
    {
        using MemoryStream all = new();
        byte[] buffer = new byte[AgentProtocol.OutputChunk];
        int n;
        while ((n = await _input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (all.Length + n > MaxInputText)
                throw new HostCommandException(
                    $"The input is larger than {MaxInputText / (1024 * 1024)} MiB."
                );
            all.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(all.GetBuffer(), 0, (int)all.Length);
    }

    /// <summary>Runs the app's function and sends its result. Ends once the program has.</summary>
    public async Task RunAsync(HostCommand? command)
    {
        Task reader = ReadFramesAsync();
        (FrameType type, string text, int exitCode) = await CallAsync(command)
            .ConfigureAwait(false);
        _returned = true;
        await _input.DisposeAsync().ConfigureAwait(false); // so the reader waits for nobody
        try
        {
            await SendResultAsync(type, text, exitCode).ConfigureAwait(false);
        }
        catch (Exception e)
            when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        // The program closes the connection once it has the result. Closing first could lose it.
        await reader.ConfigureAwait(false);
    }

    public void Dispose() => _ended.Dispose();

    private static IOException ProgramEnded(Exception? inner) =>
        new("The program in the guest that ran this host command has ended.", inner);

    private async Task<(FrameType Type, string Text, int ExitCode)> CallAsync(HostCommand? command)
    {
        if (command is null)
            return (FrameType.Stderr, $"{Name}: no such host command\n", 127);
        if (command.Description is { } description && Arguments is ["--help"])
            return (FrameType.Stdout, description + "\n", 0);
        try
        {
            (int exitCode, string output) = await command
                .Handler(this, _ended.Token)
                .ConfigureAwait(false);
            // A program's exit code is one byte. Cut to that, 256 would become a success.
            return (FrameType.Stdout, output, exitCode is >= 0 and <= 255 ? exitCode : 255);
        }
        catch (HostCommandException e)
        {
            return (FrameType.Stderr, e.Message + "\n", e.ExitCode);
        }
        catch (Exception e)
        {
            // If the program is gone, the function was cancelled, and nobody waits for its result.
            if (!_programGone)
                Trace.TraceWarning($"microvm: host command '{Name}' failed: {e}");
            string help = command.Description is null ? "" : $" See {Name} --help.";
            return (FrameType.Stderr, $"{Name}: the command failed on the host.{help}\n", 1);
        }
    }

    private async Task SendResultAsync(FrameType type, string text, int exitCode)
    {
        ReadOnlyMemory<byte> rest = Encoding.UTF8.GetBytes(text);
        for (; rest.Length > AgentProtocol.MaxChunk; rest = rest[AgentProtocol.MaxChunk..])
            await _frames
                .WriteAsync(Frames.Data(type, rest.Span[..AgentProtocol.MaxChunk]), _ended.Token)
                .ConfigureAwait(false);
        // In one write, so a short answer wakes the guest once.
        ReadOnlyMemory<byte> exited = new Exited(exitCode, "").Encode();
        byte[] last = rest.IsEmpty
            ? exited.ToArray()
            : [.. Frames.Data(type, rest.Span).Span, .. exited.Span];
        await _frames.WriteAsync(last, _ended.Token).ConfigureAwait(false);
    }

    /// <summary>Until the program has closed the connection or the VM is gone, which cancels the app's function. Never throws.</summary>
    private async Task ReadFramesAsync()
    {
        try
        {
            while (await _frames.ReadAsync(_vmGone).ConfigureAwait(false) is { } f)
            {
                switch (f.Type)
                {
                    case FrameType.Stdin:
                        await _input.WriteChunkAsync(f.Payload, _vmGone).ConfigureAwait(false);
                        break;
                    case FrameType.CloseStdin:
                        Frames.ReadEmpty(f.Payload);
                        _input.Complete();
                        break;
                    default:
                        throw new InvalidDataException(
                            $"Unexpected frame type {f.Type} from a host command."
                        );
                }
            }
        }
        catch (Exception e)
            when (e
                    is IOException
                        or ObjectDisposedException
                        or OperationCanceledException
                        or InvalidDataException
            ) { }
        _programGone = true;
        _input.Complete(ProgramEnded(null));
        // The app's function may be writing, which may never end by itself when the guest has halted.
        await _frames.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _ended.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException e) // from what the app registered on the token
        {
            Trace.TraceWarning($"microvm: cancelling host command '{Name}' failed: {e}");
        }
    }

    /// <summary>In halves of the window: a message for each chunk would slow large input down.</summary>
    private void InputChunkRead(byte[] chunk)
    {
        _frames.Reuse(chunk);
        const int Half = AgentProtocol.StdinWindow / 2;
        if (++_chunksRead % Half == 0)
            AllowInput(Half);
    }

    private void AllowInput(int chunks) =>
        _frames
            .WriteAsync(Frames.UInt(FrameType.StdinTaken, (uint)chunks), CancellationToken.None)
            .ObserveFault();

    private async Task SendAsync(FrameType type, ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        if (_returned)
            throw new InvalidOperationException("The host command has already returned.");
        try
        {
            await DataFrame
                .SendCopyAsync(
                    frame => _frames.WriteAsync(frame, CancellationToken.None),
                    type,
                    chunk,
                    ct
                )
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            _programGone = true;
            throw ProgramEnded(e);
        }
    }

    /// <summary>The guest program's standard output or error. Disposing it has no effect there: the program ends it.</summary>
    private sealed class HostCommandOutput(HostCommandSession session, FrameType type)
        : ChunkedWriteStream
    {
        protected override Task SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct) =>
            session.SendAsync(type, chunk, ct);
    }
}
