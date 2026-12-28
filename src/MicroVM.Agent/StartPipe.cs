using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>Why a command could not be started, and the exit code a shell would give: 127, 126 or 125.</summary>
internal sealed record StartFailure(int ExitCode, string Reason);

/// <summary>
/// Tells the agent whether the launcher became the command. The launcher opens the pipe close-on-exec, so it closes by
/// itself when execve succeeds; before that, a failure is written to it. A byte says that the launcher has the pipe,
/// because until then the agent must keep its own copy open.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class StartPipe : IDisposable
{
    const byte Opened = 1;
    const int MaxFailure = 4096; // a pipe takes this much in one write

    readonly SocketStream _read;
    int _write;

    StartPipe(int read, int write)
    {
        _read = new SocketStream(new Socket(new SafeSocketHandle(read, ownsHandle: true)));
        _write = write;
    }

    public static StartPipe Create()
    {
        (int read, int write) = Native.Pipe();
        return new StartPipe(read, write);
    }

    /// <summary>For <see cref="OpenAndReport"/> in the launcher.</summary>
    public string Path => $"/proc/{Environment.ProcessId}/fd/{_write}";

    /// <summary>
    /// null once the command runs. A failure without a reason means that the launcher ended before it could say more.
    /// </summary>
    /// <param name="exited">The launcher's exit.</param>
    /// <param name="ct">Cancels the wait.</param>
    public async Task<StartFailure?> WaitAsync(Task exited, CancellationToken ct)
    {
        byte[] buffer = new byte[MaxFailure];
        Task<int> opened = _read.ReadAsync(buffer.AsMemory(0, 1), ct).AsTask();
        if (await Task.WhenAny(opened, exited).ConfigureAwait(false) == exited)
            CloseWrite(); // so the read ends, if the launcher never opened the pipe
        if (await opened.ConfigureAwait(false) == 0)
            return new StartFailure(125, "");
        CloseWrite();

        int length = 0;
        int n;
        while (
            (n = await _read.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false)) > 0
            && (length += n) < buffer.Length
        ) { }
        return length == 0
            ? null
            : new StartFailure(buffer[0], Encoding.UTF8.GetString(buffer, 1, length - 1));
    }

    void CloseWrite()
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
    public static int OpenAndReport(string path)
    {
        int fd = Native.open(path, Native.O_WRONLY | Native.O_CLOEXEC);
        if (fd >= 0)
            Native.Write(fd, [Opened]);
        return fd;
    }

    /// <summary>In the launcher, which then exits.</summary>
    public static void Report(int fd, StartFailure failure)
    {
        byte[] message = [(byte)failure.ExitCode, .. Encoding.UTF8.GetBytes(failure.Reason)];
        Native.Write(fd, message.AsSpan(0, Math.Min(message.Length, MaxFailure)));
    }
}
