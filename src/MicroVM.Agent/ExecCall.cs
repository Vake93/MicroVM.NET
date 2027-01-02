using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// One Exec call: a process and its connection. A process still running when the call ends is killed. Owns the terminal.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class ExecCall : HelperCall
{
    /// <summary>The most an exited process can have left in a terminal, whose kernel buffers hold 12 KiB.</summary>
    private const int MaxLeftInTerminal = 16 * 1024;

    /// <summary>After the exit, how long background children may keep the output open.</summary>
    private static readonly TimeSpan DrainTime = TimeSpan.FromSeconds(2);

    private readonly PseudoTerminal? _terminal;
    private readonly CancellationTokenSource _processGone = new();

    /// <summary>The outputs still open now belong to children: they end once what is waiting in them is sent.</summary>
    private readonly CancellationTokenSource _drain;

    private Process? _process;

    public ExecCall(FrameStream frames, PseudoTerminal? terminal)
        : base(frames)
    {
        _terminal = terminal;
        _drain = CancellationTokenSource.CreateLinkedTokenSource(HostGone);
    }

    /// <returns>The first frame of the host's next call on this connection; null once the host has closed it.</returns>
    public async Task<Frame?> RunAsync(HelperPool helpers, LaunchSpec command)
    {
        Helper helper;
        try
        {
            helper = helpers.Take();
        }
        catch (InvalidOperationException e)
        {
            return await SendNoHelperAsync(e).ConfigureAwait(false);
        }

        _ = RefillAsync(helpers);
        Process process = helper.Process;
        _process = process;
        // From the beginning, so the host can also give up on a command that takes long to start.
        Task<Frame?> reader = ReadFramesAsync();
        Task stdin = Task.CompletedTask;
        Task outputs = Task.CompletedTask;
        bool exitReported = false;
        try
        {
            Task exited = process.WaitForExitAsync(HostGone);
            await helper
                .GiveAsync(Frames.String(FrameType.Exec, command.Serialize()), HostGone)
                .ConfigureAwait(false);
            StartFailure? failure = await helper
                .StartPipe.WaitAsync(exited, HostGone)
                .ConfigureAwait(false);
            if (failure is null)
            {
                await SendAsync(Frames.Int(FrameType.Started, process.Id)).ConfigureAwait(false);
                helper.EnlargePipes();
                outputs = CopyOutputsAsync(process);
                stdin = WriteStdinAsync(helper.Input);
                await exited.ConfigureAwait(false);
                await ReportExitAsync(process, outputs).ConfigureAwait(false);
            }
            else
            {
                await exited.ConfigureAwait(false);
                await ReportFailedStartAsync(process, failure).ConfigureAwait(false);
            }
            exitReported = true;
        }
        catch (OperationCanceledException) when (HostGone.IsCancellationRequested)
        {
            return null; // the host closed the connection; what still runs is killed below
        }
        finally
        {
            if (!process.HasExited)
                Native.SignalGroup(process.Id, Native.SIGKILL);
            else if (!exitReported)
                Native.KillOrphanedGroup(process.Id); // children that outlived it and held its output open
            await _processGone.CancelAsync().ConfigureAwait(false);
            if (!exitReported)
            {
                await StopReadingAsync().ConfigureAwait(false);
                await reader.ConfigureAwait(false); // which cancels HostGone, and that ends the outputs
            }
            Input.Complete();
            await stdin.ConfigureAwait(false);
            await outputs.ConfigureAwait(false);
            helper.Dispose();
            _terminal?.Dispose();
        }
        // The host closes the connection, or begins another call once it has read Exited. The agent never closes it first:
        // the kernel resets a closed vsock connection whose data the host hasn't taken within 8 s.
        return await reader.ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _drain.Dispose();
        _processGone.Dispose();
        base.Dispose();
    }

    protected override void Handle(Frame f)
    {
        switch (f.Type)
        {
            case FrameType.Signal:
                int signal = Frames.ReadInt(f.Payload);
                // Once it has been reaped, its pid may belong to another process.
                if (_process is not null && !_processGone.IsCancellationRequested)
                    Native.SignalGroup(_process.Id, signal);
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
                base.Handle(f);
                break;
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

    private static void CloseStdin(Stream stdin)
    {
        try
        {
            stdin.Close();
        }
        catch (IOException) { }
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

    private Task CopyPipeAsync(Stream stream, FrameType type) =>
        CopyOutputAsync(stream, Helper.PipeFd(stream), type, isTerminal: false);

    private async Task CopyOutputAsync(Stream from, int fd, FrameType type, bool isTerminal)
    {
        // The buffer is the frame, so nothing is copied.
        byte[] frame = ArrayPool<byte>.Shared.Rent(Frames.DataOffset + AgentProtocol.OutputChunk);
        Memory<byte> data = frame.AsMemory(Frames.DataOffset, AgentProtocol.OutputChunk);
        bool isSending = false;
        try
        {
            await CopyAsync().ConfigureAwait(false);
        }
        // The host is gone, or a terminal's last slave was closed.
        catch (Exception e)
            when (GuestAgentService.IsGone(e) || e is IOException or OperationCanceledException) { }
        if (!isSending) // after a cancelled send, the frame still goes out
            ArrayPool<byte>.Shared.Return(frame);

        async Task CopyAsync()
        {
            while (await ReadUntilDrainAsync(from, data).ConfigureAwait(false) is { } n)
            {
                if (n == 0)
                    return;
                int count = n;
                // A terminal gives at most 4 KiB at a time, however much is waiting.
                while (isTerminal && count < data.Length && Native.BytesWaiting(fd) > 0)
                    count += await from.ReadAsync(data[count..], HostGone).ConfigureAwait(false);
                await SendFrameAsync(count).ConfigureAwait(false);
            }

            // Everything the exited process wrote is waiting by now. Children may keep adding to it, so stop there.
            int left = isTerminal ? MaxLeftInTerminal : Native.BytesWaiting(fd);
            while (left > 0 && await HasMoreAsync(fd).ConfigureAwait(false))
            {
                int n = await from.ReadAsync(data[..Math.Min(left, data.Length)], HostGone)
                    .ConfigureAwait(false);
                if (n == 0)
                    return;
                await SendFrameAsync(n).ConfigureAwait(false);
                left -= n;
            }
        }

        async Task SendFrameAsync(int count)
        {
            isSending = true;
            await SendAsync(Frames.DataInPlace(type, frame, count)).ConfigureAwait(false);
            isSending = false;
        }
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

    /// <summary>Once the process has exited: sends the rest of its output, then Exited.</summary>
    private async Task ReportExitAsync(Process process, Task outputs)
    {
        await _processGone.CancelAsync().ConfigureAwait(false);
        _terminal?.ReleaseSlave();
        _drain.CancelAfter(DrainTime);
        await outputs.ConfigureAwait(false);
        await SendLastAsync(new Exited(process.ExitCode, "").Encode()).ConfigureAwait(false);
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
            byte[] text = new byte[Math.Min(Native.BytesWaiting(Helper.PipeFd(errors)), 4096)];
            if (text.Length > 0)
                reason += ": " + Encoding.UTF8.GetString(text, 0, errors.Read(text)).Trim();
        }
        await SendLastAsync(new Exited(failure.ExitCode, reason).Encode()).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes stdin at the process's pace, until the process has closed it or exited. Never throws.
    /// </summary>
    private async Task WriteStdinAsync(Stream stdin)
    {
        await WriteInputAsync(chunk => WriteChunkAsync(stdin, chunk)).ConfigureAwait(false);
        CloseStdin(stdin);
    }

    /// <summary>Writes one chunk; null ends the input. Returns false once stdin is closed.</summary>
    private async Task<bool> WriteChunkAsync(Stream stdin, byte[]? chunk)
    {
        CancellationToken processGone = _processGone.Token;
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
                await stdin.WriteAsync(chunk, processGone).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
        {
            CloseStdin(stdin);
            return false;
        }
    }
}
