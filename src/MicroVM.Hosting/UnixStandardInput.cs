using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.Hosting;

/// <summary>File descriptor 0, read only once poll says it won't block.</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal sealed unsafe partial class UnixStandardInput : IHostInput
{
    private const short PollIn = 0x1;
    private const short PollHup = 0x10;
    private const int EIntr = 4;
    private static readonly int s_eAgain = OperatingSystem.IsMacOS() ? 35 : 11;

    public int Read(Span<byte> buffer, int timeoutMs) => ReadFd0(buffer, timeoutMs);

    public void Dispose() { }

    /// <summary>Also for <see cref="UnixConsole"/>: the same descriptor, in raw mode.</summary>
    internal static int ReadFd0(Span<byte> buffer, int timeoutMs)
    {
        PollFd fd = new() { Fd = 0, Events = PollIn };
        int ready = poll(&fd, 1, timeoutMs);
        if (ready == 0 || ready < 0 && Marshal.GetLastPInvokeError() == EIntr)
            return 0;
        if (ready < 0 || (fd.Revents & (PollIn | PollHup)) == 0)
            return -1; // POLLERR or POLLNVAL: nothing more will come
        fixed (byte* p = buffer)
        {
            nint n = read(0, p, (nuint)buffer.Length);
            if (n >= 0)
                return n > 0 ? (int)n : -1;
            int errno = Marshal.GetLastPInvokeError();
            return errno == EIntr || errno == s_eAgain ? 0 : -1;
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(PollFd* fds, nuint count, int timeoutMs);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint read(int fd, byte* buffer, nuint count);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }
}
