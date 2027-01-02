using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// A pseudo-terminal in the image's devpts instance. The launcher opens <see cref="SlavePath"/> as its controlling
/// terminal; inside the image the same terminal is /dev/pts/N.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class PseudoTerminal : IDisposable
{
    private int _slave; // ours, so the master doesn't report a hangup before the launcher opens it

    private PseudoTerminal(int master, int slave, string slavePath)
    {
        (Master, _slave, SlavePath) = (master, slave, slavePath);
        Stream = new SocketStream(new Socket(new SafeSocketHandle(master, ownsHandle: true)));
    }

    public string SlavePath { get; }

    /// <summary>The master's fd, which <see cref="Stream"/> owns.</summary>
    public int Master { get; }

    /// <summary>What the process prints, and its input. Reads fail once every slave is closed.</summary>
    public Stream Stream { get; }

    public static unsafe PseudoTerminal Open(string root, uint columns, uint rows)
    {
        const int Flags = Native.O_RDWR | Native.O_NOCTTY | Native.O_CLOEXEC;
        int master = Native.open(root + "/dev/pts/ptmx", Flags | Native.O_NONBLOCK);
        if (master < 0)
            throw Failure("open /dev/pts/ptmx");
        int slave = -1;
        try
        {
            int unlock = 0;
            if (Native.ioctlPtr(master, Native.TIOCSPTLCK, &unlock) != 0)
                throw Failure("unlock the pseudo-terminal");
            uint number;
            if (Native.ioctlPtr(master, Native.TIOCGPTN, &number) != 0)
                throw Failure("get the pseudo-terminal number");
            string slavePath = $"{root}/dev/pts/{number}";
            slave = Native.open(slavePath, Flags);
            if (slave < 0)
                throw Failure("open " + slavePath);
            UseUtf8(slave);
            Resize(master, columns, rows);
            return new PseudoTerminal(master, slave, slavePath);
        }
        catch
        {
            if (slave >= 0)
                Native.close(slave);
            Native.close(master);
            throw;
        }
    }

    public void Resize(uint columns, uint rows) => Resize(Master, columns, rows);

    /// <summary>Call once the process has exited: then reads end when the last of its descendants lets go.</summary>
    public void ReleaseSlave()
    {
        int slave = Interlocked.Exchange(ref _slave, -1);
        if (slave >= 0)
            Native.close(slave);
    }

    public void Dispose()
    {
        ReleaseSlave();
        Stream.Dispose();
    }

    private static unsafe void Resize(int master, uint columns, uint rows)
    {
        Native.WinSize size = new()
        {
            Columns = (ushort)Math.Clamp(columns, 1, ushort.MaxValue),
            Rows = (ushort)Math.Clamp(rows, 1, ushort.MaxValue),
        };
        if (Native.ioctlPtr(master, Native.TIOCSWINSZ, &size) != 0)
            throw Failure("resize the terminal");
    }

    /// <summary>Makes Backspace erase a whole character, not one byte of it, in programs without a line editor.</summary>
    private static unsafe void UseUtf8(int slave)
    {
        Native.Termios settings;
        if (Native.ioctlPtr(slave, Native.TCGETS, &settings) != 0)
            throw Failure("read the terminal's settings");
        settings.InputFlags |= Native.IUTF8;
        if (Native.ioctlPtr(slave, Native.TCSETS, &settings) != 0)
            throw Failure("set the terminal to UTF-8");
    }

    /// <summary>The host puts "Could not start sh: " before the message.</summary>
    private static AgentException Failure(string what) =>
        new($"could not {what}: {Native.ErrnoText(Native.Errno)}");
}
