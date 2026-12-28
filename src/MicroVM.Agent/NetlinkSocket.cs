namespace MicroVM.Agent;

/// <summary>One rtnetlink socket; each request waits for its acknowledgement.</summary>
[SupportedOSPlatform("linux")]
internal sealed unsafe partial class NetlinkSocket : IDisposable
{
    private const int AF_NETLINK = 16,
        SOCK_RAW = 3,
        NETLINK_ROUTE = 0,
        SOL_SOCKET = 1,
        SO_RCVTIMEO = 20;

    private readonly int _fd;
    private uint _seq;

    public NetlinkSocket()
    {
        _fd = Native.socket(AF_NETLINK, SOCK_RAW | Native.SOCK_CLOEXEC, NETLINK_ROUTE);
        if (_fd < 0)
            throw Error($"netlink socket failed: errno {Marshal.GetLastPInvokeError()}.");
        Timeval timeout = new() { Seconds = 5 }; // the kernel answers at once; never hang Configure
        if (setsockopt(_fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, (uint)sizeof(Timeval)) != 0)
            throw Error($"netlink setsockopt failed: errno {Marshal.GetLastPInvokeError()}.");
    }

    public void Request(Func<uint, byte[]> build, string what)
    {
        uint seq = ++_seq;
        byte[] message = build(seq);
        fixed (byte* p = message)
        {
            if (send(_fd, p, (nuint)message.Length, 0) != message.Length)
                throw Error(
                    $"Could not {what}: netlink send failed, errno {Marshal.GetLastPInvokeError()}."
                );
        }
        byte[] buffer = new byte[8192];
        while (true)
        {
            nint n;
            fixed (byte* p = buffer)
                n = recv(_fd, p, (nuint)buffer.Length, 0);
            if (n < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno == Native.EINTR)
                    continue;
                throw Error($"Could not {what}: no netlink reply, errno {errno}.");
            }
            if (NetlinkMessages.ReadAck(buffer.AsSpan(0, (int)n), seq) is { } error)
            {
                if (error != 0)
                    throw Error($"Could not {what}: errno {error}.");
                return;
            }
        }
    }

    public void Dispose() => Native.close(_fd);

    private static AgentException Error(string message) => new(message);

    [StructLayout(LayoutKind.Sequential)]
    private struct Timeval
    {
        public long Seconds;
        public long Microseconds;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsockopt(int fd, int level, int name, void* value, uint length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint send(int fd, byte* buf, nuint len, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint recv(int fd, byte* buf, nuint len, int flags);
}
