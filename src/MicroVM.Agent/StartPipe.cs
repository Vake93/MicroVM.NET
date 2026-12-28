using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>Why a command could not be started, and the exit code a shell would give: 127, 126 or 125.</summary>
internal sealed record StartFailure(int ExitCode, string Reason);

/// <summary>
/// Tells the agent whether the launcher became the command. The launcher opens the pipe close-on-exec, so execve closes
/// it. Before that, the launcher writes a failure, or that it is ready for execve: if the pipe closes without either,
/// the launcher was killed or crashed. Until one arrives, the agent must keep its own copy open.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class StartPipe : IDisposable
{
    private const byte Ready = 1; // any value that isn't a failure's exit code
    private const int MaxFailure = 4096; // a pipe takes this much in one write

    private readonly SocketStream _read;
    private int _write;

    private StartPipe(int read, int write)
    {
        _read = new SocketStream(new Socket(new SafeSocketHandle(read, ownsHandle: true)));
        _write = write;
    }

    public static StartPipe Create()
    {
        (int read, int write) = Native.Pipe();
        return new StartPipe(read, write);
    }

    /// <summary>For <see cref="Open"/> in the launcher.</summary>
    public string Path => $"/proc/{Environment.ProcessId}/fd/{_write}";

    /// <summary>
    /// null once the command runs. A failure without a reason means that the launcher ended before it could say more.
    /// </summary>
    /// <param name="exited">The launcher's exit.</param>
    /// <param name="ct">Cancels the wait.</param>
    public async Task<StartFailure?> WaitAsync(Task exited, CancellationToken ct)
    {
        byte[] buffer = new byte[1 + MaxFailure];
        Task<int> first = _read.ReadAsync(buffer.AsMemory(0, 1), ct).AsTask();
        // So the read ends if the launcher never opened the pipe. Not when the wait was cancelled: the launcher may still
        // run, and would open whatever got the fd's number next.
        if (
            await Task.WhenAny(first, exited).ConfigureAwait(false) == exited
            && exited.IsCompletedSuccessfully
        )
            CloseWrite();
        int length = await first.ConfigureAwait(false);
        if (length == 0)
            return new StartFailure(125, "");
        CloseWrite();

        int n;
        while (
            (n = await _read.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false)) > 0
            && (length += n) < buffer.Length
        ) { }
        int start = buffer[0] == Ready ? 1 : 0;
        return start == length
            ? null
            : new StartFailure(
                buffer[start],
                Encoding.UTF8.GetString(buffer, start + 1, length - start - 1)
            );
    }

    private void CloseWrite()
    {
        int write = Interlocked.Exchange(ref _write, -1);
        if (write >= 0)
            Native.close(write);
    }

    public void Dispose()
    {
        CloseWrite();
        _read.Dispose();
    }

    /// <summary>In the launcher. Returns the pipe's fd, or -1 with errno set.</summary>
    public static int Open(string path) => Native.open(path, Native.O_WRONLY | Native.O_CLOEXEC);

    /// <summary>In the launcher, once only execve is left to do.</summary>
    public static void ReportReady(int fd) => _ = Native.WriteAll(fd, [Ready]);

    /// <summary>In the launcher, which then exits.</summary>
    public static void Report(int fd, StartFailure failure)
    {
        byte[] message = [(byte)failure.ExitCode, .. Encoding.UTF8.GetBytes(failure.Reason)];
        _ = Native.WriteAll(fd, message.AsSpan(0, Math.Min(message.Length, MaxFailure)));
    }
}
