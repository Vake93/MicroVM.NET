using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace M0.GrpcGuest;

sealed class VsockEndPoint(uint port) : EndPoint
{
    public uint Port { get; } = port;

    public override string ToString() => $"vsock:{Port}";
}

/// <summary>Kestrel transport for AF_VSOCK. Kestrel picks it for VsockEndPoint only.</summary>
sealed class VsockListenerFactory(ILoggerFactory loggerFactory)
    : IConnectionListenerFactory,
        IConnectionListenerFactorySelector
{
    public bool CanBind(EndPoint endpoint) => endpoint is VsockEndPoint;

    public ValueTask<IConnectionListener> BindAsync(
        EndPoint endpoint,
        CancellationToken cancellationToken
    )
    {
        var ep = (VsockEndPoint)endpoint;
        var factory = new SocketConnectionContextFactory(
            new SocketConnectionFactoryOptions(),
            loggerFactory.CreateLogger("vsock")
        );
        return new(new VsockListener(ep, Native.Listen(ep.Port), factory));
    }
}

sealed class VsockListener : IConnectionListener
{
    readonly int _fd;
    readonly SocketConnectionContextFactory _factory;
    readonly Channel<Socket> _accepted = Channel.CreateBounded<Socket>(16);
    readonly Thread _thread;
    volatile bool _closed;

    public EndPoint EndPoint { get; }

    public VsockListener(VsockEndPoint endPoint, int fd, SocketConnectionContextFactory factory)
    {
        EndPoint = endPoint;
        _fd = fd;
        _factory = factory;
        // .NET can't Accept on a wrapped AF_VSOCK listener, so accept natively on a thread.
        _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "vsock-accept" };
        _thread.Start();
    }

    void AcceptLoop()
    {
        try
        {
            while (!_closed)
            {
                var s = Native.Accept(_fd);
                if (s is null)
                    break;
                if (!_accepted.Writer.TryWrite(s))
                    _accepted.Writer.WriteAsync(s).AsTask().GetAwaiter().GetResult();
            }
            _accepted.Writer.TryComplete();
        }
        catch (Exception e)
        {
            _accepted.Writer.TryComplete(e);
        }
    }

    public async ValueTask<ConnectionContext?> AcceptAsync(
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var socket = await _accepted.Reader.ReadAsync(cancellationToken);
            return _factory.Create(socket);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public ValueTask UnbindAsync(CancellationToken cancellationToken = default)
    {
        _closed = true;
        Native.Shutdown(_fd); // wakes accept()
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _closed = true;
        Native.Shutdown(_fd);
        _thread.Join(1000);
        Native.Close(_fd);
        _factory.Dispose();
        return ValueTask.CompletedTask;
    }
}

static unsafe class Native
{
    const int AF_VSOCK = 40;
    const int SOCK_STREAM = 1;
    const int SOCK_CLOEXEC = 0x80000;
    const int EINTR = 4;
    const int SHUT_RDWR = 2;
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
    static extern int shutdown(int fd, int how);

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

    /// <summary>Blocking accept. Null once the listener is shut down.</summary>
    public static Socket? Accept(int fd)
    {
        while (true)
        {
            var c = accept4(fd, null, null, SOCK_CLOEXEC);
            if (c >= 0)
                return new Socket(new SafeSocketHandle((IntPtr)c, ownsHandle: true));
            var errno = Marshal.GetLastPInvokeError();
            if (errno == EINTR)
                continue;
            return null; // EINVAL/EBADF after shutdown
        }
    }

    public static void Shutdown(int fd) => shutdown(fd, SHUT_RDWR);

    public static void Close(int fd) => close(fd);
}
