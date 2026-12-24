using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Channels;

namespace MicroVM.Agent;

/// <summary>
/// One Exec call: a process and its connection. The frame reader never waits for the process, so signals and a close get
/// through even if it doesn't read stdin. A process still running when the call ends is killed.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class ExecCall(FrameStream frames, PseudoTerminal? terminal) : IDisposable
{
    /// <summary>After the exit, how long background children may keep the output open.</summary>
    static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(2);

    /// <summary>The most an exited process can have left in a pipe (the kernel's default pipe-max-size), and one chunk.</summary>
    const long MaxLeftInPipe = 1024 * 1024 + AgentProtocol.MaxChunk;

    /// <summary>The same for a terminal, whose kernel buffers hold 12 KiB.</summary>
    const long MaxLeftInTerminal = 16 * 1024 + AgentProtocol.MaxChunk;

    /// <summary><see cref="DrainTime"/> is over: the pumps look for the moment when their output is empty.</summary>
    volatile bool _draining;

    readonly CancellationTokenSource _hostGone = new();
    readonly CancellationTokenSource _processGone = new();
    readonly CancellationTokenSource _stop = new();

    /// <summary>Stdin chunks to write; null closes stdin. The window bounds it.</summary>
    readonly Channel<byte[]?> _stdin = Channel.CreateUnbounded<byte[]?>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
    );
    int _stdinPending;

    // Frames to the host. Exited is the last: nothing is sent after it.
    readonly SemaphoreSlim _sendGate = new(1, 1);
    bool _sentLast;

    public async Task RunAsync(ProcessStartInfo launcher)
    {
        Process process;
        try
        {
            process = Process.Start(launcher)
                ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            string error = "Could not start the launcher: " + e.Message;
            await SendAsync(new Exited(125, error).Encode(), last: true).ConfigureAwait(false);
            await ReadFramesAsync(null).ConfigureAwait(false);
            return;
        }

        Task reader = Task.CompletedTask;
        Task stdin = Task.CompletedTask;
        List<OutputPump> pumps = [];
        bool exitReported = false;
        try
        {
            await SendAsync(Frames.Int(FrameType.Started, process.Id)).ConfigureAwait(false);
            pumps = StartOutput(process);
            reader = ReadFramesAsync(process);
            stdin = WriteStdinAsync(process.StandardInput.BaseStream);

            try
            {
                await process.WaitForExitAsync(_hostGone.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // the host closed the connection; the process is killed below
            }
            await ReportExitAsync(process, pumps).ConfigureAwait(false);
            exitReported = true;
            // The kernel resets a closed vsock connection whose data the host hasn't taken within 8 s, so the host
            // closes first: it does so as soon as it has read Exited.
            await reader.ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
                Native.SignalGroup(process.Id, Native.SIGKILL);
            else if (!exitReported)
                Native.KillOrphanedGroup(process.Id); // children that outlived it and held its output open
            await _processGone.CancelAsync().ConfigureAwait(false);
            await _stop.CancelAsync().ConfigureAwait(false);
            await reader.ConfigureAwait(false);
            await stdin.ConfigureAwait(false);
            // The reader cancelled _hostGone, which ends the pumps. They must end before the streams are closed here and
            // the terminal by the caller.
            await Task.WhenAll(pumps.Select(p => p.Completion)).ConfigureAwait(false);
            // Process.Dispose leaves these open, and a child still writing would then hang instead of getting an error.
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            process.Dispose();
        }
    }

    /// <summary>Starts copying the process's output to the host.</summary>
    List<OutputPump> StartOutput(Process process)
    {
        OutputPump stdout = new(this, FrameType.Stdout, MaxLeftInPipe);
        OutputPump stderr = new(this, FrameType.Stderr, MaxLeftInPipe);
        List<OutputPump> pumps = [stdout, stderr];
        stdout.Start(process.StandardOutput.BaseStream);
        stderr.Start(process.StandardError.BaseStream);
        // With a terminal, the pipes carry only the launcher's own errors, from before it switched to the terminal.
        if (terminal is null)
            return pumps;
        OutputPump screen = new(this, FrameType.Stdout, MaxLeftInTerminal);
        screen.Start(terminal);
        pumps.Add(screen);
        return pumps;
    }

    /// <summary>Once the process has exited: sends the rest of its output, then Exited.</summary>
    async Task ReportExitAsync(Process process, List<OutputPump> pumps)
    {
        await _processGone.CancelAsync().ConfigureAwait(false);
        terminal?.ReleaseSlave();
        await DrainAsync(pumps).ConfigureAwait(false);
        await SendAsync(new Exited(process.ExitCode, "").Encode(), last: true)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the host's frames until the connection ends: the host is gone, so a running process is killed. Never throws.
    /// </summary>
    async Task ReadFramesAsync(Process? process)
    {
        try
        {
            while (await frames.ReadAsync(_stop.Token).ConfigureAwait(false) is { } f)
                Handle(f, process);
        }
        catch (Exception e)
            when (GuestAgentService.IsGone(e)
                || e is InvalidDataException or OperationCanceledException
            ) { }
        finally
        {
            _stdin.Writer.TryComplete();
            await _hostGone.CancelAsync().ConfigureAwait(false);
        }
    }

    void Handle(Frame f, Process? process)
    {
        switch (f.Type)
        {
            case FrameType.Stdin:
                if (Interlocked.Increment(ref _stdinPending) > AgentProtocol.StdinWindow)
                    throw new InvalidDataException(
                        "The host sent more stdin than the window allows."
                    );
                _stdin.Writer.TryWrite(f.Payload);
                break;
            case FrameType.CloseStdin:
                Frames.ReadEmpty(f.Payload);
                _stdin.Writer.TryWrite(null);
                break;
            case FrameType.Signal:
                int signal = Frames.ReadInt(f.Payload);
                // Once it has been reaped, its pid may belong to another process.
                if (process is not null && !_processGone.IsCancellationRequested)
                    Native.SignalGroup(process.Id, signal);
                break;
            case FrameType.Resize:
                TerminalSize size = TerminalSize.Decode(f.Payload);
                try
                {
                    terminal?.Resize(size.Columns, size.Rows);
                }
                catch (AgentException) { } // the terminal is going away with its process
                break;
            default:
                throw new InvalidDataException($"Unexpected frame type {f.Type} in an Exec call.");
        }
    }

    /// <summary>
    /// Writes stdin at the process's pace, and gives each chunk's place in the window back to the host. Once the process
    /// has closed its stdin or exited, the rest is discarded. Never throws.
    /// </summary>
    async Task WriteStdinAsync(Stream stdin)
    {
        CancellationToken processGone = _processGone.Token;
        bool open = true;
        try
        {
            await foreach (byte[]? chunk in _stdin.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (open)
                    open = await WriteChunkAsync(stdin, chunk, processGone).ConfigureAwait(false);
                if (chunk is null)
                    continue;
                Interlocked.Decrement(ref _stdinPending);
                await SendAsync(Frames.Empty(FrameType.StdinTaken)).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (GuestAgentService.IsGone(e) || e is OperationCanceledException)
        { }
        finally
        {
            if (open)
                CloseStdin(stdin);
        }
    }

    /// <summary>Writes one chunk; null ends the input. Returns false once stdin is closed.</summary>
    async Task<bool> WriteChunkAsync(Stream stdin, byte[]? chunk, CancellationToken processGone)
    {
        try
        {
            // The line discipline turns Ctrl+C into SIGINT for the foreground job, and Ctrl+D (0x04) at the start of a
            // line into the end of the input.
            if (terminal is not null)
                await terminal.WriteAsync(chunk ?? [0x04], processGone).ConfigureAwait(false);
            else if (chunk is null)
            {
                CloseStdin(stdin);
                return false;
            }
            else
            {
                await stdin.WriteAsync(chunk, processGone).ConfigureAwait(false);
                await stdin.FlushAsync(processGone).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            CloseStdin(stdin);
            return false;
        }
    }

    static void CloseStdin(Stream stdin)
    {
        try
        {
            stdin.Close();
        }
        catch (IOException) { }
    }

    /// <summary>
    /// Waits until the exited process's output is sent, however slowly the host reads. Children may hold it open forever:
    /// after <see cref="DrainTime"/>, an output also ends once it was empty, is idle, or has sent more than the process
    /// can have left in it.
    /// </summary>
    async Task DrainAsync(List<OutputPump> pumps)
    {
        long[] sentAtExit = [.. pumps.Select(p => p.Sent)];
        Task all = Task.WhenAll(pumps.Select(p => p.Completion));
        await Task.WhenAny(all, Task.Delay(DrainTime, _hostGone.Token)).ConfigureAwait(false);
        _draining = true;
        while (!all.IsCompleted && !_hostGone.IsCancellationRequested)
        {
            int[] reads = [.. pumps.Select(p => p.Reads)];
            await Task.WhenAny(all, Task.Delay(100, _hostGone.Token)).ConfigureAwait(false);
            if (
                pumps
                    .Index()
                    .All(p =>
                        p.Item.Completion.IsCompleted
                        || p.Item.WasEmpty
                        || p.Item.Sent - sentAtExit[p.Index] >= p.Item.MaxLeft
                        || (!p.Item.IsSending && p.Item.Reads == reads[p.Index])
                    )
            )
                return;
        }
    }

    async Task SendAsync(ReadOnlyMemory<byte> frame, bool last = false)
    {
        await _sendGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_sentLast)
                return;
            _sentLast = last;
            await frames.WriteAsync(frame, _hostGone.Token).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public void Dispose()
    {
        _hostGone.Dispose();
        _processGone.Dispose();
        _stop.Dispose();
        _sendGate.Dispose();
    }

    /// <summary>Copies one of the process's outputs to the host. Its buffer is the frame, so nothing is copied.</summary>
    sealed class OutputPump(ExecCall call, FrameType type, long maxLeft)
    {
        /// <summary>A terminal silent for this long is empty: the kernel refills it from a second buffer.</summary>
        const int TerminalEmptyMs = 10;

        readonly byte[] _frame = new byte[Frames.DataOffset + AgentProtocol.MaxChunk];
        long _sent;
        volatile int _reads;
        volatile bool _sending;
        volatile bool _wasEmpty;

        public Task Completion { get; private set; } = Task.CompletedTask;
        public long Sent => Interlocked.Read(ref _sent);
        public int Reads => _reads;
        public bool IsSending => _sending;

        /// <summary>The most the process can have left unread when it exited.</summary>
        public long MaxLeft => maxLeft;

        /// <summary>The output was empty while draining, and everything read until then is sent.</summary>
        public bool WasEmpty => _wasEmpty;

        public void Start(Stream from) => Completion = PumpAsync(from);

        public void Start(PseudoTerminal from) =>
            Completion = Task.Factory.StartNew(
                () => Pump(from),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );

        async Task PumpAsync(Stream from)
        {
            CancellationToken hostGone = call._hostGone.Token;
            try
            {
                while (true)
                {
                    bool draining = call._draining;
                    int n = await from.ReadAsync(_frame.AsMemory(Frames.DataOffset), hostGone)
                        .ConfigureAwait(false);
                    if (n == 0)
                        return;
                    await SendAsync(n).ConfigureAwait(false);
                    // A pipe gives less than asked for only when that empties it.
                    if (draining && n < AgentProtocol.MaxChunk)
                        _wasEmpty = true;
                }
            }
            catch (Exception e) when (IsEnd(e)) { }
        }

        /// <summary>Ends when every slave is closed, or soon after the call stops.</summary>
        void Pump(PseudoTerminal from)
        {
            try
            {
                while (!call._stop.IsCancellationRequested)
                {
                    bool draining = call._draining;
                    int n = from.Read(
                        _frame.AsSpan(Frames.DataOffset),
                        draining ? TerminalEmptyMs : 100
                    );
                    if (n < 0)
                        return;
                    if (n > 0)
                        SendAsync(n).GetAwaiter().GetResult();
                    else if (draining)
                        _wasEmpty = true;
                }
            }
            catch (Exception e) when (IsEnd(e)) { }
        }

        async Task SendAsync(int count)
        {
            _sending = true;
            _reads++;
            await call.SendAsync(Frames.DataInPlace(type, _frame, count)).ConfigureAwait(false);
            Interlocked.Add(ref _sent, count);
            _sending = false;
        }

        static bool IsEnd(Exception e) =>
            GuestAgentService.IsGone(e)
            || e is IOException or OperationCanceledException or InvalidOperationException;
    }
}
