using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Threading.Channels;

namespace MicroVM.Agent;

/// <summary>
/// One Exec call: a process and its connection. The frame reader never waits for the process, so signals and a close get
/// through even if it doesn't read stdin. A process still running when the call ends is killed.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class ExecCall : IDisposable
{
    /// <summary>After the exit, how long background children may keep the output open.</summary>
    static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(2);

    /// <summary>The most an exited process can have left in a terminal, whose kernel buffers hold 12 KiB.</summary>
    const int MaxLeftInTerminal = 16 * 1024;

    /// <summary>
    /// The most output in one frame. With its header a frame must fit in one vsock packet, at most 64 KiB, or a few bytes
    /// of each full one travel in a packet of their own.
    /// </summary>
    const int OutputChunk = 60 * 1024;

    readonly FrameStream _frames;
    readonly PseudoTerminal? _terminal;

    readonly CancellationTokenSource _hostGone = new();
    readonly CancellationTokenSource _processGone = new();
    readonly CancellationTokenSource _stop = new();

    /// <summary>The outputs still open now belong to children: they end once what is waiting in them is sent.</summary>
    readonly CancellationTokenSource _drain;

    /// <summary>Stdin chunks to write; null closes stdin. The window bounds it.</summary>
    readonly Channel<byte[]?> _stdin = Channel.CreateUnbounded<byte[]?>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
    );
    int _stdinPending;

    // Frames to the host. Exited is the last: nothing is sent after it.
    readonly SemaphoreSlim _sendGate = new(1, 1);
    bool _sentLast;

    public ExecCall(FrameStream frames, PseudoTerminal? terminal)
    {
        _frames = frames;
        _terminal = terminal;
        _drain = CancellationTokenSource.CreateLinkedTokenSource(_hostGone.Token);
    }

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
        Task outputs = Task.CompletedTask;
        bool exitReported = false;
        try
        {
            await SendAsync(Frames.Int(FrameType.Started, process.Id)).ConfigureAwait(false);
            EnlargePipes(process);
            outputs = CopyOutputsAsync(process);
            reader = ReadFramesAsync(process);
            stdin = WriteStdinAsync(process.StandardInput.BaseStream);

            try
            {
                await process.WaitForExitAsync(_hostGone.Token).ConfigureAwait(false);
                await ReportExitAsync(process, outputs).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_hostGone.IsCancellationRequested)
            {
                return; // the host closed the connection; what still runs is killed below
            }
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
            // The reader cancelled _hostGone, which ends the outputs. They must end before their streams are closed, here
            // and by the caller.
            await outputs.ConfigureAwait(false);
            // Process.Dispose leaves these open, and a child still writing would then hang instead of getting an error.
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            process.Dispose();
        }
    }

    static void EnlargePipes(Process process)
    {
        foreach (
            Stream s in (Stream[])
                [process.StandardInput.BaseStream, process.StandardOutput.BaseStream]
        )
            Native.EnlargePipe((int)((PipeStream)s).SafePipeHandle.DangerousGetHandle());
    }

    /// <summary>Copies the process's output to the host. Ends once every writer has closed it, or on <see cref="_drain"/>.</summary>
    Task CopyOutputsAsync(Process process)
    {
        Task pipes = Task.WhenAll(
            CopyPipeAsync(process.StandardOutput.BaseStream, FrameType.Stdout),
            CopyPipeAsync(process.StandardError.BaseStream, FrameType.Stderr)
        );
        // With a terminal, the pipes carry only the launcher's own errors, from before it switched to the terminal.
        return _terminal is null
            ? pipes
            : Task.WhenAll(
                pipes,
                CopyOutputAsync(
                    _terminal.Stream,
                    _terminal.Master,
                    FrameType.Stdout,
                    isTerminal: true
                )
            );
    }

    /// <summary>On Linux, Process's streams are pipes, which give their fd.</summary>
    Task CopyPipeAsync(Stream stream, FrameType type)
    {
        int fd = (int)((PipeStream)stream).SafePipeHandle.DangerousGetHandle();
        return CopyOutputAsync(stream, fd, type, isTerminal: false);
    }

    async Task CopyOutputAsync(Stream from, int fd, FrameType type, bool isTerminal)
    {
        // The buffer is the frame, so nothing is copied.
        byte[] frame = new byte[Frames.DataOffset + OutputChunk];
        Memory<byte> data = frame.AsMemory(Frames.DataOffset);
        try
        {
            while (await ReadUntilDrainAsync(from, data).ConfigureAwait(false) is { } n)
            {
                if (n == 0)
                    return;
                await SendAsync(Frames.DataInPlace(type, frame, n)).ConfigureAwait(false);
            }

            // Everything the exited process wrote is waiting by now. Children may keep adding to it, so stop there.
            int left = isTerminal ? MaxLeftInTerminal : Native.BytesWaiting(fd);
            while (left > 0 && await HasMoreAsync(fd).ConfigureAwait(false))
            {
                int n = await from.ReadAsync(data[..Math.Min(left, data.Length)], _hostGone.Token)
                    .ConfigureAwait(false);
                if (n == 0)
                    return;
                await SendAsync(Frames.DataInPlace(type, frame, n)).ConfigureAwait(false);
                left -= n;
            }
        }
        // The host is gone, or a terminal's last slave was closed.
        catch (Exception e)
            when (GuestAgentService.IsGone(e) || e is IOException or OperationCanceledException) { }
    }

    /// <summary>null once <see cref="_drain"/> is cancelled.</summary>
    async ValueTask<int?> ReadUntilDrainAsync(Stream from, Memory<byte> data)
    {
        try
        {
            return await from.ReadAsync(data, _drain.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The kernel refills a terminal from a second buffer, so give it a moment.</summary>
    static async ValueTask<bool> HasMoreAsync(int fd)
    {
        if (Native.BytesWaiting(fd) > 0)
            return true;
        await Task.Delay(10).ConfigureAwait(false);
        return Native.BytesWaiting(fd) > 0;
    }

    /// <summary>Once the process has exited: sends the rest of its output, then Exited.</summary>
    async Task ReportExitAsync(Process process, Task outputs)
    {
        await _processGone.CancelAsync().ConfigureAwait(false);
        _terminal?.ReleaseSlave();
        _drain.CancelAfter(DrainTime);
        await outputs.ConfigureAwait(false);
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
            while (await _frames.ReadAsync(_stop.Token).ConfigureAwait(false) is { } f)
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
                    _terminal?.Resize(size.Columns, size.Rows);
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
            if (_terminal is not null)
                await _terminal
                    .Stream.WriteAsync(chunk ?? [0x04], processGone)
                    .ConfigureAwait(false);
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
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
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

    async Task SendAsync(ReadOnlyMemory<byte> frame, bool last = false)
    {
        await _sendGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_sentLast)
                return;
            _sentLast = last;
            await _frames.WriteAsync(frame, _hostGone.Token).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public void Dispose()
    {
        _drain.Dispose();
        _hostGone.Dispose();
        _processGone.Dispose();
        _stop.Dispose();
        _sendGate.Dispose();
    }
}
