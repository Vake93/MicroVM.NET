// M0.4 guest side: a vsock echo server. Throwaway code.
// Usage: vsock-echo <port>
using System.Net.Sockets;
using System.Runtime.InteropServices;

uint port = args.Length > 0 ? uint.Parse(args[0]) : 1234;
var listenFd = Vsock.Listen(port);
Console.WriteLine($"vsock-echo listening on {port}");

while (true)
{
    // A Socket wrapping a listening AF_VSOCK fd refuses Accept (it can't tell the
    // socket is bound), so accept natively and wrap only the connected fd.
    var client = Vsock.Accept(listenFd);
    _ = Task.Run(async () =>
    {
        try
        {
            using (client)
            {
                var buf = new byte[64 * 1024];
                long total = 0;
                int n;
                while ((n = await client.ReceiveAsync(buf, SocketFlags.None)) > 0)
                {
                    var sent = 0;
                    while (sent < n)
                        sent += await client.SendAsync(
                            buf.AsMemory(sent, n - sent),
                            SocketFlags.None
                        );
                    total += n;
                }
                Console.WriteLine($"vsock-echo: connection closed after {total} bytes");
            }
        }
        catch (Exception e)
        {
            Console.WriteLine($"vsock-echo: connection failed: {e}");
        }
    });
}

static unsafe class Vsock
{
    const int AF_VSOCK = 40;
    const int SOCK_STREAM = 1;
    const int SOCK_CLOEXEC = 0x80000;
    const int EINTR = 4;
    const uint VMADDR_CID_ANY = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    struct SockaddrVm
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

    [DllImport("libc", SetLastError = true)]
    static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    static extern int bind(int fd, SockaddrVm* addr, int len);

    [DllImport("libc", SetLastError = true)]
    static extern int listen(int fd, int backlog);

    [DllImport("libc", SetLastError = true)]
    static extern int accept4(int fd, void* addr, void* len, int flags);

    [DllImport("libc", SetLastError = true)]
    static extern int close(int fd);

    public static int Listen(uint port)
    {
        var fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (fd < 0)
            throw new InvalidOperationException(
                $"socket(AF_VSOCK) failed: errno {Marshal.GetLastPInvokeError()}"
            );
        var addr = new SockaddrVm
        {
            Family = AF_VSOCK,
            Port = port,
            Cid = VMADDR_CID_ANY,
        };
        if (bind(fd, &addr, sizeof(SockaddrVm)) != 0 || listen(fd, 128) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            close(fd);
            throw new InvalidOperationException(
                $"bind/listen on vsock port {port} failed: errno {errno}"
            );
        }
        return fd;
    }

    /// <summary>Blocking accept; returns the connection wrapped in a Socket.</summary>
    public static Socket Accept(int listenFd)
    {
        while (true)
        {
            var fd = accept4(listenFd, null, null, SOCK_CLOEXEC);
            if (fd >= 0)
                return new Socket(new SafeSocketHandle((IntPtr)fd, ownsHandle: true));
            var errno = Marshal.GetLastPInvokeError();
            if (errno != EINTR)
                throw new InvalidOperationException($"accept4 failed: errno {errno}");
        }
    }
}
