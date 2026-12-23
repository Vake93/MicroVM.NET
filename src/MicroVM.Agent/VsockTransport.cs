using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// A connected vsock socket as a stream. <see cref="NetworkStream"/> refuses it: a <see cref="Socket"/> made from an
/// AF_VSOCK fd doesn't report itself as connected. Owns the socket.
/// </summary>
internal sealed class VsockStream(Socket socket) : Stream
{
    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    ) => socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        while (!buffer.IsEmpty)
        {
            int n = await socket
                .SendAsync(buffer, SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);
            buffer = buffer[n..];
        }
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken
    ) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        socket.Receive(buffer, offset, count, SocketFlags.None);

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            int n = socket.Send(buffer, offset, count, SocketFlags.None);
            offset += n;
            count -= n;
        }
    }

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            socket.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// AF_VSOCK listening. .NET can't Accept on a Socket wrapping a listening AF_VSOCK fd (SPEC section 3, A5), so accept4
/// runs natively and only connected fds are wrapped.
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class VsockNative
{
    const int AF_VSOCK = 40;
    const int SOCK_STREAM = 1;
    const int SOCK_CLOEXEC = 0x80000;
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
    private static partial int close(int fd);

    public static int Listen(uint port)
    {
        int fd = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (fd < 0)
            throw new InvalidOperationException(
                $"socket(AF_VSOCK) failed: {Native.ErrnoText(Native.Errno)}"
            );
        SockaddrVm addr = new()
        {
            Family = AF_VSOCK,
            Port = port,
            Cid = VMADDR_CID_ANY,
        };
        if (bind(fd, &addr, sizeof(SockaddrVm)) != 0 || listen(fd, 128) != 0)
        {
            int errno = Native.Errno;
            close(fd);
            throw new InvalidOperationException(
                $"bind/listen on vsock port {port} failed: {Native.ErrnoText(errno)}"
            );
        }
        return fd;
    }

    /// <summary>Blocking accept of one connection.</summary>
    public static Socket Accept(int fd)
    {
        while (true)
        {
            int c = accept4(fd, null, null, SOCK_CLOEXEC);
            if (c >= 0)
                return new Socket(new SafeSocketHandle(c, ownsHandle: true));
            int errno = Native.Errno;
            if (errno is not (Native.EINTR or Native.ECONNABORTED))
                throw new InvalidOperationException(
                    $"accept on vsock failed: {Native.ErrnoText(errno)}"
                );
        }
    }
}
