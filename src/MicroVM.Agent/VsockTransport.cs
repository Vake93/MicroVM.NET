using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace MicroVM.Agent;

internal sealed class VsockEndPoint(uint port) : EndPoint
{
    public uint Port { get; } = port;

    public override string ToString() => $"vsock:{Port}";
}

/// <summary>
/// Kestrel transport for AF_VSOCK, picked for <see cref="VsockEndPoint"/> only. .NET can't Accept on a Socket wrapping a
/// listening AF_VSOCK fd (SPEC section 3, A5), so accept4 runs natively and only connected fds are wrapped.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class VsockListenerFactory(ILoggerFactory loggerFactory)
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
        return new(new VsockListener(ep, VsockNative.Listen(ep.Port), factory));
    }
}

[SupportedOSPlatform("linux")]
internal sealed class VsockListener : IConnectionListener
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
        _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "vsock-accept" };
        _thread.Start();
    }

    void AcceptLoop()
    {
        try
        {
            while (!_closed)
            {
                var s = VsockNative.Accept(_fd);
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
            var socket = await _accepted.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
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
        VsockNative.Shutdown(_fd); // wakes accept4
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _closed = true;
        VsockNative.Shutdown(_fd);
        _thread.Join(1000);
        VsockNative.Close(_fd);
        _factory.Dispose();
        return ValueTask.CompletedTask;
    }
}

[SupportedOSPlatform("linux")]
internal static unsafe partial class VsockNative
{
    const int AF_VSOCK = 40;
    const int SOCK_STREAM = 1;
    const int SOCK_CLOEXEC = 0x80000;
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

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socket(int domain, int type, int protocol);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int bind(int fd, SockaddrVm* addr, int len);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int listen(int fd, int backlog);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int accept4(int fd, void* addr, void* len, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shutdown(int fd, int how);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);

    public static int Listen(uint port)
    {
        var fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (fd < 0)
            throw new InvalidOperationException(
                $"socket(AF_VSOCK) failed: {Native.ErrnoText(Native.Errno)}"
            );
        var addr = new SockaddrVm
        {
            Family = AF_VSOCK,
            Port = port,
            Cid = VMADDR_CID_ANY,
        };
        if (bind(fd, &addr, sizeof(SockaddrVm)) != 0 || listen(fd, 128) != 0)
        {
            var errno = Native.Errno;
            close(fd);
            throw new InvalidOperationException(
                $"bind/listen on vsock port {port} failed: {Native.ErrnoText(errno)}"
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
                return new Socket(new SafeSocketHandle(c, ownsHandle: true));
            if (Native.Errno == Native.EINTR)
                continue;
            return null; // EINVAL or EBADF after shutdown
        }
    }

    public static void Shutdown(int fd) => shutdown(fd, SHUT_RDWR);

    public static void Close(int fd) => close(fd);
}
