using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.Hosting;

/// <summary>The terminal in raw mode (cfmakeraw): no echo, no line editing, Ctrl+C arrives as a byte.</summary>
[SupportedOSPlatform("linux")]
internal sealed unsafe partial class LinuxConsole : IHostConsole
{
    const int TermiosBytes = 128; // struct termios is 60 bytes on x64 and arm64; libc only reads and writes it
    const int TcsaNow = 0;
    const short PollIn = 1;
    readonly byte[] _saved;
    int _disposed;

    LinuxConsole(byte[] saved) => _saved = saved;

    public static LinuxConsole? Open()
    {
        if (isatty(0) != 1 || isatty(1) != 1)
            return null;
        byte[] saved = new byte[TermiosBytes];
        byte[] raw = new byte[TermiosBytes];
        fixed (byte* s = saved)
        fixed (byte* r = raw)
        {
            if (tcgetattr(0, s) != 0)
                return null;
            saved.CopyTo(raw, 0);
            cfmakeraw(r);
            if (tcsetattr(0, TcsaNow, r) != 0)
                return null;
        }
        return new LinuxConsole(saved);
    }

    public (int Columns, int Rows) Size => (Console.WindowWidth, Console.WindowHeight);

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        PollFd fd = new() { Fd = 0, Events = PollIn };
        if (poll(&fd, 1, timeoutMs) <= 0 || (fd.Revents & PollIn) == 0)
            return 0;
        fixed (byte* p = buffer)
        {
            nint n = read(0, p, (nuint)buffer.Length);
            return n > 0 ? (int)n : 0;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        fixed (byte* s = _saved)
            tcsetattr(0, TcsaNow, s);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport("libc")]
    private static partial int isatty(int fd);

    [LibraryImport("libc")]
    private static partial int tcgetattr(int fd, byte* termios);

    [LibraryImport("libc")]
    private static partial int tcsetattr(int fd, int when, byte* termios);

    [LibraryImport("libc")]
    private static partial void cfmakeraw(byte* termios);

    [LibraryImport("libc")]
    private static partial int poll(PollFd* fds, nuint count, int timeoutMs);

    [LibraryImport("libc")]
    private static partial nint read(int fd, byte* buffer, nuint count);
}
