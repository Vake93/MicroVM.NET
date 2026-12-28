using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.Hosting;

/// <summary>The terminal in raw mode (cfmakeraw): no echo, no line editing, Ctrl+C arrives as a byte.</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal sealed unsafe partial class UnixConsole : IHostConsole
{
    // struct termios is 60 bytes on Linux and 72 on macOS; libc only reads and writes it.
    private const int TermiosBytes = 128;
    private const int TcsaNow = 0;
    private readonly byte[] _saved;
    private int _disposed;

    private UnixConsole(byte[] saved) => _saved = saved;

    public static UnixConsole? Open()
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
        return new UnixConsole(saved);
    }

    public (int Columns, int Rows) Size => (Console.WindowWidth, Console.WindowHeight);

    public int Read(Span<byte> buffer, int timeoutMs) =>
        UnixStandardInput.ReadFd0(buffer, timeoutMs);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        fixed (byte* s = _saved)
            tcsetattr(0, TcsaNow, s);
    }

    [LibraryImport("libc")]
    private static partial int isatty(int fd);

    [LibraryImport("libc")]
    private static partial int tcgetattr(int fd, byte* termios);

    [LibraryImport("libc")]
    private static partial int tcsetattr(int fd, int when, byte* termios);

    [LibraryImport("libc")]
    private static partial void cfmakeraw(byte* termios);
}
