using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// AF_VSOCK listening and connecting. .NET can't Accept on a Socket wrapping a listening AF_VSOCK fd (SPEC section 3,
/// A5), so accept4 runs natively and only connected fds are wrapped.
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class VsockNative
{
    private const int AF_VSOCK = 40;
    private const int SOCK_STREAM = 1;
    private const uint VMADDR_CID_ANY = 0xFFFFFFFF;
    private const uint VMADDR_CID_HOST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct SockaddrVm
    {
        public ushort Family;
        public ushort Reserved1;
        public uint Port;
        public uint Cid;
        public byte Flags;
        public byte Zero0,
            Zero1,
            Zero2;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int bind(int fd, SockaddrVm* addr, int len);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int listen(int fd, int backlog);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int connect(int fd, SockaddrVm* addr, int len);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int accept4(int fd, SockaddrVm* addr, int* len, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsockopt(int fd, int level, int name, void* value, int length);

    private static int CreateSocket()
    {
        int fd = Native.socket(AF_VSOCK, SOCK_STREAM | Native.SOCK_CLOEXEC, 0);
        return fd >= 0
            ? fd
            : throw new InvalidOperationException(
                $"socket(AF_VSOCK) failed: {Native.ErrnoText(Native.Errno)}"
            );
    }

    /// <summary>
    /// Blocking connect to a port the host listens on. It waits for a busy host: the kernel's own limit is 2 s, and
    /// missing it would end the VM, although the host's StartTimeout is what decides how long a start may take.
    /// </summary>
    public static Socket ConnectToHost(uint port)
    {
        const int SO_VM_SOCKETS_CONNECT_TIMEOUT = 6;
        int fd = CreateSocket();
        SockaddrVm addr = new()
        {
            Family = AF_VSOCK,
            Port = port,
            Cid = VMADDR_CID_HOST,
        };
        long* timeout = stackalloc long[2] { 3600, 0 }; // struct timeval: seconds, microseconds
        if (
            setsockopt(fd, AF_VSOCK, SO_VM_SOCKETS_CONNECT_TIMEOUT, timeout, 2 * sizeof(long)) != 0
            || connect(fd, &addr, sizeof(SockaddrVm)) != 0
        )
        {
            int errno = Native.Errno;
            Native.close(fd);
            throw new InvalidOperationException(
                $"Could not connect to the host on vsock port {port}: {Native.ErrnoText(errno)}"
            );
        }
        return new Socket(new SafeSocketHandle(fd, ownsHandle: true));
    }

    /// <summary>
    /// The kernel refuses connections when more than this many wait for <see cref="Accept"/>. As many as openvmm keeps
    /// open at a time.
    /// </summary>
    private const int MaxWaiting = 1024;

    public static int Listen(uint port)
    {
        int fd = CreateSocket();
        SockaddrVm addr = new()
        {
            Family = AF_VSOCK,
            Port = port,
            Cid = VMADDR_CID_ANY,
        };
        if (bind(fd, &addr, sizeof(SockaddrVm)) != 0 || listen(fd, MaxWaiting) != 0)
        {
            int errno = Native.Errno;
            Native.close(fd);
            throw new InvalidOperationException(
                $"bind/listen on vsock port {port} failed: {Native.ErrnoText(errno)}"
            );
        }
        return fd;
    }

    /// <summary>
    /// Blocking accept of one connection from the host. The agent runs commands as root for whoever connects, so
    /// connections from inside the guest (loopback) or from VMs nested in it are closed.
    /// </summary>
    public static Socket Accept(int fd)
    {
        while (true)
        {
            SockaddrVm peer = new();
            int length = sizeof(SockaddrVm);
            int c = accept4(fd, &peer, &length, Native.SOCK_CLOEXEC);
            if (c >= 0)
            {
                if (peer.Cid == VMADDR_CID_HOST)
                    return new Socket(new SafeSocketHandle(c, ownsHandle: true));
                Native.close(c);
                continue;
            }
            int errno = Native.Errno;
            if (errno is Native.EMFILE or Native.ENFILE or Native.ENOBUFS or Native.ENOMEM)
            {
                // Out of files or memory for now. Ending here would end PID 1, and with it the VM.
                Native.WriteConsole(
                    $"microvm-agent: accept on vsock: {Native.ErrnoText(errno)}; retrying\n"
                );
                Thread.Sleep(500);
                continue;
            }
            if (errno is not (Native.EINTR or Native.ECONNABORTED))
                throw new InvalidOperationException(
                    $"accept on vsock failed: {Native.ErrnoText(errno)}"
                );
        }
    }
}
