using System.Net;
using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// One Connect call: a TCP connection to a server on the guest's loopback, relayed to the host. It uses frames, not raw
/// bytes, because OpenVMM turns a half-close by the host into a full close.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class ConnectCall(FrameStream frames, AgentState state)
{
    /// <summary>After the host is done, how long the server may take to read what the host sent before that.</summary>
    private static readonly TimeSpan FlushTime = TimeSpan.FromSeconds(10);

    private readonly InputWindow _input = new();
    private readonly CancellationTokenSource _hostDone = new();
    private readonly CancellationTokenSource _flushTimeout = new();
    private readonly SemaphoreSlim _writing = new(1, 1); // held until the write's error, if any, is in _writeError
    private volatile SocketException? _writeError;
    private int _counted;

    /// <summary>
    /// Ends once the host has closed its connection (null) or begins another call on it, with that call's first frame. The
    /// server may still be reading what the host wrote.
    /// </summary>
    public async Task<Frame?> RunAsync(uint port)
    {
        if (port is < 1 or > 65535)
            throw new AgentException($"Port {port} is not from 1 to 65535.");
        state.CallStarted();
        _counted = 1;
        // From the start, so a host that gives up also ends the attempt to connect.
        Task<Frame?> reader = ReadFramesAsync();
        Task server = ServeAsync((int)port);
        if (await Task.WhenAny(server, reader).ConfigureAwait(false) == server)
            await server.ConfigureAwait(false); // throws only what nobody expected, which the caller reports
        Frame? next = await reader.ConfigureAwait(false);
        _ = server.ContinueWith(
            _ => Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        return next;
    }

    /// <summary>A server that listens on "localhost" may have only one of the two addresses.</summary>
    private static async Task<Socket> ConnectAsync(int port, CancellationToken ct)
    {
        try
        {
            return await ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
        {
            try
            {
                return await ConnectAsync(IPAddress.IPv6Loopback, port, ct).ConfigureAwait(false);
            }
            catch (SocketException) { } // the first error says more, for example when the guest has no IPv6
            throw;
        }
    }

    private static async Task<Socket> ConnectAsync(
        IPAddress address,
        int port,
        CancellationToken ct
    )
    {
        Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            if (Equals(socket.LocalEndPoint, socket.RemoteEndPoint))
            {
                // Nobody listens there, but Linux picked the same port as the source, and TCP connects such a socket to
                // itself. A reset frees the port at once for the real server.
                socket.LingerState = new LingerOption(true, 0);
                throw new SocketException((int)SocketError.ConnectionRefused);
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Nothing more goes either way: both sides have closed the connection, or one has reset it.</summary>
    private static bool IsOver(Socket server)
    {
        const int IPPROTO_TCP = 6,
            TCP_INFO = 11,
            TCP_CLOSE = 7;
        Span<byte> info = stackalloc byte[8]; // the start of struct tcp_info, whose first byte is the state
        return server.GetRawSocketOption(IPPROTO_TCP, TCP_INFO, info) > 0 && info[0] == TCP_CLOSE;
    }

    private static ReadOnlyMemory<byte> ToFrame(SocketException e) =>
        new Disconnected((int)e.SocketErrorCode, e.Message).Encode();

    private async Task ServeAsync(int port)
    {
        try
        {
            using Socket server = await ConnectAsync(port, _hostDone.Token).ConfigureAwait(false);
            await SendAsync(Frames.Empty(FrameType.Connected)).ConfigureAwait(false);
            await RelayAsync(server).ConfigureAwait(false);
        }
        catch (SocketException e)
        {
            await SendAsync(ToFrame(e)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { } // the host is gone
        finally
        {
            StopCounting();
        }
    }

    /// <summary>
    /// Until the server has closed and the host is done. After the host, the server gets <see cref="FlushTime"/> to read
    /// what the host wrote, as with any TCP connection.
    /// </summary>
    private async Task RelayAsync(Socket server)
    {
        Task<bool> output = CopyOutputAsync(server);
        await WriteInputAsync(server, output).ConfigureAwait(false);
        await output.ConfigureAwait(false);
    }

    /// <summary>
    /// Copies what the server sends to the host, then reports how it ended: false if that was with an error. Goes on
    /// without the host, because closing a socket with unread data would discard what the server has yet to get. Never
    /// throws.
    /// </summary>
    private async Task<bool> CopyOutputAsync(Socket server)
    {
        SocketException? error = null;
        try
        {
            // The buffer is the frame, so nothing is copied.
            byte[] frame = new byte[Frames.DataOffset + AgentProtocol.OutputChunk];
            Memory<byte> data = frame.AsMemory(Frames.DataOffset);
            int n = -1;
            while (n != 0 && !_hostDone.IsCancellationRequested)
            {
                n = await ReceiveAsync(data).ConfigureAwait(false);
                if (n > 0)
                {
                    await SendAsync(Frames.DataInPlace(FrameType.Stdout, frame, n))
                        .ConfigureAwait(false);
                    state.OutputSent();
                }
            }
            if (n != 0)
            {
                byte[] unwanted = new byte[AgentProtocol.OutputChunk]; // the last frame may still be on its way out
                while (await ReceiveAsync(unwanted).ConfigureAwait(false) > 0) { }
            }
            else
                error = await FindResetAsync(server).ConfigureAwait(false);
        }
        catch (SocketException e)
        {
            error = e;
        }
        catch (OperationCanceledException) { } // the host is done, and the server didn't close in time
        await SendAsync(error is null ? Frames.Empty(FrameType.CloseStdout) : ToFrame(error))
            .ConfigureAwait(false);
        return error is null;

        ValueTask<int> ReceiveAsync(Memory<byte> buffer) =>
            server.ReceiveAsync(buffer, SocketFlags.None, _flushTimeout.Token);
    }

    /// <summary>
    /// Linux reports a reset once. If a write got it, reads see a normal end, and the host would take a cut-off answer for
    /// a whole one. Returns null if the server did close in order.
    /// </summary>
    private async Task<SocketException?> FindResetAsync(Socket server)
    {
        // Otherwise only the server's side has ended, and a write may take as long as it likes.
        if (!IsOver(server))
            return null;
        await _writing.WaitAsync().ConfigureAwait(false);
        _writing.Release();
        // Shutdown (EPIPE) means that the server had closed its side first and was then sent more.
        return _writeError is { SocketErrorCode: not SocketError.Shutdown } e ? e : null;
    }

    /// <summary>
    /// Writes the host's bytes to the server, at its pace. Once the server has stopped reading for good, the rest is
    /// discarded. Never throws.
    /// </summary>
    private async Task WriteInputAsync(Socket server, Task<bool> output)
    {
        SocketStream stream = new(server);
        Task report = Task.CompletedTask;
        bool open = true;
        await foreach (byte[]? chunk in _input.ReadAllAsync().ConfigureAwait(false))
        {
            if (open)
                await WriteOrEndAsync(chunk).ConfigureAwait(false);
            if (chunk is null)
                continue;
            frames.Reuse(chunk);
            if (_input.Taken() is > 0 and uint count)
                await SendAsync(Frames.UInt(FrameType.StdinTaken, count)).ConfigureAwait(false);
        }
        if (open)
            await WriteOrEndAsync(null).ConfigureAwait(false);
        await report.ConfigureAwait(false);

        async Task WriteOrEndAsync(byte[]? data)
        {
            await _writing.WaitAsync().ConfigureAwait(false);
            try
            {
                if (data is not null)
                {
                    await stream.WriteAsync(data, _flushTimeout.Token).ConfigureAwait(false);
                    return;
                }
                server.Shutdown(SocketShutdown.Send);
            }
            catch (SocketException e)
            {
                _writeError = e;
                report = ReportWriteErrorAsync(e, output);
            }
            catch (OperationCanceledException) { } // the host is done, and the server didn't read the rest in time
            finally
            {
                _writing.Release();
            }
            open = false;
        }
    }

    /// <summary>After the output: the server may have answered before it stopped reading.</summary>
    private async Task ReportWriteErrorAsync(SocketException e, Task<bool> output)
    {
        if (await output.ConfigureAwait(false))
            await SendAsync(ToFrame(e)).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the host's frames until it closes the connection (null) or, after Close, begins another call. Never throws.
    /// </summary>
    private async Task<Frame?> ReadFramesAsync()
    {
        try
        {
            while (await frames.ReadAsync(CancellationToken.None).ConfigureAwait(false) is { } f)
            {
                if (f.Type != FrameType.Close)
                {
                    Handle(f);
                    continue;
                }
                Frames.ReadEmpty(f.Payload);
                await EndInputAsync().ConfigureAwait(false);
                await frames
                    .WriteAsync(Frames.Empty(FrameType.Closed), CancellationToken.None, last: true)
                    .ConfigureAwait(false);
                return await frames.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (GuestAgentService.IsGone(e) || e is OperationCanceledException)
        { }
        catch (InvalidDataException e)
        {
            GuestAgentService.LogBrokenProtocol(e);
        }
        finally
        {
            await EndInputAsync().ConfigureAwait(false);
        }
        return null;
    }

    private void Handle(Frame f)
    {
        switch (f.Type)
        {
            case FrameType.Stdin:
                _input.Add(f.Payload);
                break;
            case FrameType.CloseStdin:
                Frames.ReadEmpty(f.Payload);
                _input.AddEnd();
                break;
            case FrameType.OutputTaken:
                Frames.ReadEmpty(f.Payload);
                StopCounting();
                break;
            default:
                throw new InvalidDataException(
                    $"Unexpected frame type {f.Type} in a Connect call."
                );
        }
    }

    /// <summary>The host is done or gone: nothing more comes from it, and nothing more goes to it.</summary>
    private async Task EndInputAsync()
    {
        if (_hostDone.IsCancellationRequested)
            return;
        StopCounting();
        _input.Complete();
        _flushTimeout.CancelAfter(FlushTime);
        await _hostDone.CancelAsync().ConfigureAwait(false);
    }

    /// <summary>Does nothing once the host is done.</summary>
    private async Task SendAsync(ReadOnlyMemory<byte> frame)
    {
        try
        {
            await frames.WriteAsync(frame, _hostDone.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (GuestAgentService.IsGone(e) || e is OperationCanceledException)
        { }
    }

    /// <summary>The host has all the output, or wants no more: a stop needn't wait for this call.</summary>
    private void StopCounting()
    {
        if (Interlocked.Exchange(ref _counted, 0) == 1)
            state.CallEnded();
    }

    private void Dispose()
    {
        _hostDone.Dispose();
        _flushTimeout.Dispose();
        _writing.Dispose();
    }
}
