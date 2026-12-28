using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// One Exec call: a process and its connection. The frame reader never waits for the process, so signals and a close get
/// through even if it doesn't read stdin. A process still running when the call ends is killed.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class ExecCall : IDisposable
{
    /// <summary>After the exit, how long background children may keep the output open.</summary>
    private static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(2);

    /// <summary>The most an exited process can have left in a terminal, whose kernel buffers hold 12 KiB.</summary>
    private const int MaxLeftInTerminal = 16 * 1024;

    private readonly FrameStream _frames;
    private readonly PseudoTerminal? _terminal;

    private readonly CancellationTokenSource _hostGone = new();
    private readonly CancellationTokenSource _processGone = new();
    private readonly CancellationTokenSource _stop = new();

    /// <summary>The outputs still open now belong to children: they end once what is waiting in them is sent.</summary>
    private readonly CancellationTokenSource _drain;

    private readonly InputWindow _stdin = new();

    // Frames to the host. Exited is the last: nothing is sent after it.
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private bool _sentLast;

    public ExecCall(FrameStream frames, PseudoTerminal? terminal)
    {
        _frames = frames;
        _terminal = terminal;
        _drain = CancellationTokenSource.CreateLinkedTokenSource(_hostGone.Token);
    }

    /// <param name="helper">This binary, as the launcher of a command or the helper of a file call.</param>
    /// <param name="start">Only for a launcher: says when the command runs, or why it can't.</param>
    public async Task RunAsync(ProcessStartInfo helper, StartPipe? start = null)
    {
        Process process;
        try
        {
            process = Process.Start(helper)
                ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            string error = "the guest could not create a process: " + e.Message;
            await SendAsync(new Exited(125, error).Encode(), last: true).ConfigureAwait(false);
            await ReadFramesAsync(null).ConfigureAwait(false);
            return;
        }

        // From the beginning, so the host can also give up on a command that takes long to start.
        Task reader = ReadFramesAsync(process);
        Task stdin = Task.CompletedTask;
        Task outputs = Task.CompletedTask;
        bool exitReported = false;
        try
        {
            try
            {
                Task exited = process.WaitForExitAsync(_hostGone.Token);
                StartFailure? failure = start is null
                    ? null
                    : await start.WaitAsync(exited, _hostGone.Token).ConfigureAwait(false);
                if (failure is null)
                {
                    await SendAsync(Frames.Int(FrameType.Started, process.Id))
                        .ConfigureAwait(false);
                    EnlargePipes(process);
                    outputs = CopyOutputsAsync(process);
                    stdin = WriteStdinAsync(process.StandardInput.BaseStream);
                    await exited.ConfigureAwait(false);
                    await ReportExitAsync(process, outputs).ConfigureAwait(false);
                }
                else
                {
                    await exited.ConfigureAwait(false);
                    await ReportFailedStartAsync(process, failure).ConfigureAwait(false);
                }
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

    private static void EnlargePipes(Process process)
    {
        foreach (
            Stream s in (Stream[])
                [process.StandardInput.BaseStream, process.StandardOutput.BaseStream]
        )
            Native.EnlargePipe((int)((PipeStream)s).SafePipeHandle.DangerousGetHandle());
    }

    /// <summary>Copies the process's output to the host. Ends once every writer has closed it, or on <see cref="_drain"/>.</summary>
    private Task CopyOutputsAsync(Process process)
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
    private Task CopyPipeAsync(Stream stream, FrameType type)
    {
        int fd = (int)((PipeStream)stream).SafePipeHandle.DangerousGetHandle();
        return CopyOutputAsync(stream, fd, type, isTerminal: false);
    }

    private async Task CopyOutputAsync(Stream from, int fd, FrameType type, bool isTerminal)
    {
        // The buffer is the frame, so nothing is copied.
        byte[] frame = new byte[Frames.DataOffset + AgentProtocol.OutputChunk];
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
    private async ValueTask<int?> ReadUntilDrainAsync(Stream from, Memory<byte> data)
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
    private static async ValueTask<bool> HasMoreAsync(int fd)
    {
        if (Native.BytesWaiting(fd) > 0)
            return true;
        await Task.Delay(10).ConfigureAwait(false);
        return Native.BytesWaiting(fd) > 0;
    }

    /// <summary>Once the process has exited: sends the rest of its output, then Exited.</summary>
    private async Task ReportExitAsync(Process process, Task outputs)
    {
        await _processGone.CancelAsync().ConfigureAwait(false);
        _terminal?.ReleaseSlave();
        _drain.CancelAfter(DrainTime);
        await outputs.ConfigureAwait(false);
        await SendAsync(new Exited(process.ExitCode, "").Encode(), last: true)
            .ConfigureAwait(false);
    }

    /// <summary>The launcher has exited without becoming the command. Sends Exited with the reason, and no Started.</summary>
    private async Task ReportFailedStartAsync(Process process, StartFailure failure)
    {
        await _processGone.CancelAsync().ConfigureAwait(false);
        string reason = failure.Reason;
        if (reason.Length == 0)
        {
            reason = $"the launcher ended with exit code {process.ExitCode}";
            Stream errors = process.StandardError.BaseStream;
            int fd = (int)((PipeStream)errors).SafePipeHandle.DangerousGetHandle();
            byte[] text = new byte[Math.Min(Native.BytesWaiting(fd), 4096)];
            if (text.Length > 0)
                reason += ": " + Encoding.UTF8.GetString(text, 0, errors.Read(text)).Trim();
        }
        await SendAsync(new Exited(failure.ExitCode, reason).Encode(), last: true)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the host's frames until the connection ends: the host is gone, so a running process is killed. Never throws.
    /// </summary>
    private async Task ReadFramesAsync(Process? process)
    {
        try
        {
            while (await _frames.ReadAsync(_stop.Token).ConfigureAwait(false) is { } f)
                Handle(f, process);
        }
        catch (Exception e) when (GuestAgentService.IsGone(e) || e is OperationCanceledException)
        { }
        catch (InvalidDataException e)
        {
            GuestAgentService.LogBrokenProtocol(e);
        }
        finally
        {
            _stdin.Complete();
            await _hostGone.CancelAsync().ConfigureAwait(false);
        }
    }

    private void Handle(Frame f, Process? process)
    {
        switch (f.Type)
        {
            case FrameType.Stdin:
                _stdin.Add(f.Payload);
                break;
            case FrameType.CloseStdin:
                Frames.ReadEmpty(f.Payload);
                _stdin.AddEnd();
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
    private async Task WriteStdinAsync(Stream stdin)
    {
        CancellationToken processGone = _processGone.Token;
        bool open = true;
        try
        {
            await foreach (byte[]? chunk in _stdin.ReadAllAsync().ConfigureAwait(false))
            {
                if (open)
                    open = await WriteChunkAsync(stdin, chunk, processGone).ConfigureAwait(false);
                if (chunk is null)
                    continue;
                if (_stdin.Taken() is > 0 and uint count)
                    await SendAsync(Frames.UInt(FrameType.StdinTaken, count)).ConfigureAwait(false);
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
    private async Task<bool> WriteChunkAsync(
        Stream stdin,
        byte[]? chunk,
        CancellationToken processGone
    )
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

    private static void CloseStdin(Stream stdin)
    {
        try
        {
            stdin.Close();
        }
        catch (IOException) { }
    }

    private async Task SendAsync(ReadOnlyMemory<byte> frame, bool last = false)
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
