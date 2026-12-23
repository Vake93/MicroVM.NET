namespace MicroVM.Agent;

/// <summary>
/// A pseudo-terminal in the image's devpts instance. The launcher opens <see cref="SlavePath"/> as its controlling
/// terminal; inside the image the same terminal is /dev/pts/N.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class PseudoTerminal : IDisposable
{
    readonly int _master;
    int _slave; // ours, so the master doesn't report a hangup before the launcher opens it

    public string SlavePath { get; }

    PseudoTerminal(int master, int slave, string slavePath) =>
        (_master, _slave, SlavePath) = (master, slave, slavePath);

    public static unsafe PseudoTerminal Open(string root, uint columns, uint rows)
    {
        const int Flags = Native.O_RDWR | Native.O_NOCTTY | Native.O_CLOEXEC;
        int master = Native.open(root + "/dev/pts/ptmx", Flags | Native.O_NONBLOCK);
        if (master < 0)
            throw Failure("open /dev/pts/ptmx");
        try
        {
            int unlock = 0;
            if (Native.ioctlPtr(master, Native.TIOCSPTLCK, &unlock) != 0)
                throw Failure("unlock the pseudo-terminal");
            uint number;
            if (Native.ioctlPtr(master, Native.TIOCGPTN, &number) != 0)
                throw Failure("get the pseudo-terminal number");
            string slavePath = $"{root}/dev/pts/{number}";
            int slave = Native.open(slavePath, Flags);
            if (slave < 0)
                throw Failure("open " + slavePath);
            PseudoTerminal pty = new(master, slave, slavePath);
            pty.Resize(columns, rows);
            return pty;
        }
        catch
        {
            Native.close(master);
            throw;
        }
    }

    public unsafe void Resize(uint columns, uint rows)
    {
        Native.WinSize size = new()
        {
            Columns = (ushort)Math.Clamp(columns, 1, ushort.MaxValue),
            Rows = (ushort)Math.Clamp(rows, 1, ushort.MaxValue),
        };
        if (Native.ioctlPtr(_master, Native.TIOCSWINSZ, &size) != 0)
            throw Failure("resize the terminal");
    }

    /// <summary>Call once the process has exited: then reads end when the last of its descendants lets go.</summary>
    public void ReleaseSlave()
    {
        int slave = Interlocked.Exchange(ref _slave, -1);
        if (slave >= 0)
            Native.close(slave);
    }

    /// <summary>Bytes read; 0 when nothing arrived within <paramref name="timeoutMs"/>; -1 once every slave is closed.</summary>
    public unsafe int Read(Span<byte> buffer, int timeoutMs)
    {
        Native.PollFd fd = new() { Fd = _master, Events = Native.POLLIN };
        int ready = Native.poll(&fd, 1, timeoutMs);
        if (ready == 0 || (ready < 0 && Native.Errno == Native.EINTR))
            return 0;
        if (ready < 0)
            return -1;
        if ((fd.Revents & Native.POLLIN) == 0)
            return -1; // POLLHUP or POLLERR with nothing left to read
        fixed (byte* p = buffer)
        {
            nint n = Native.read(_master, p, (nuint)buffer.Length);
            if (n > 0)
                return (int)n;
            int errno = Native.Errno;
            return errno is Native.EINTR or Native.EAGAIN ? 0 : -1; // EIO: every slave closed
        }
    }

    /// <summary>Waits while the terminal's input is full, which it stays until the process reads.</summary>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (true)
        {
            data = data[Write(data.Span)..];
            if (data.IsEmpty)
                return;
            await Task.Delay(10, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Writes what fits now. Returns the bytes written.</summary>
    unsafe int Write(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            int done = 0;
            while (done < data.Length)
            {
                nint n = Native.write(_master, p + done, (nuint)(data.Length - done));
                if (n < 0)
                {
                    int errno = Native.Errno;
                    if (errno == Native.EINTR)
                        continue;
                    if (errno == Native.EAGAIN)
                        break;
                    throw new IOException(
                        $"Writing to the terminal failed: {Native.ErrnoText(errno)}"
                    );
                }
                done += (int)n;
            }
            return done;
        }
    }

    public void Dispose()
    {
        ReleaseSlave();
        Native.close(_master);
    }

    static AgentException Failure(string what) =>
        new($"Could not {what}: {Native.ErrnoText(Native.Errno)}");
}
