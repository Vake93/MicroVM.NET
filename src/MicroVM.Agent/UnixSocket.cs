namespace MicroVM.Agent;

/// <summary>
/// Unix sockets that hand over an open file, which .NET's Socket can't do. All calls block. The structs are the kernel's:
/// on a 64-bit little-endian machine, musl's own ones have the same layout.
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class UnixSocket
{
    private const int AF_UNIX = 1;
    private const int SOCK_STREAM = 1;
    private const int SOL_SOCKET = 1;
    private const int SCM_RIGHTS = 1;
    private const int MSG_NOSIGNAL = 0x4000;
    private const int MSG_CMSG_CLOEXEC = 0x40000000;
    private const int MaxPath = 108;

    /// <summary>The kernel allows as many by default (net.core.somaxconn). Further programs wait in connect.</summary>
    private const int MaxWaiting = 4096;

    [StructLayout(LayoutKind.Sequential)]
    private struct SockaddrUn
    {
        public ushort Family;
        public fixed byte Path[MaxPath];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVec
    {
        public byte* Base;
        public nuint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MessageHeader
    {
        public void* Name;
        public nuint NameLength;
        public IoVec* Data;
        public nuint DataCount;
        public void* Control;
        public nuint ControlLength;
        public nuint Flags;
    }

    /// <summary>A control message with one file.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileMessage
    {
        public nuint Length;
        public int Level;
        public int Type;
        public int File;
        public int Padding;
    }

    /// <summary>The length field leaves out the padding.</summary>
    private static readonly nuint FileMessageLength = (nuint)(sizeof(FileMessage) - sizeof(int));

    [LibraryImport("libc", SetLastError = true)]
    private static partial int bind(int fd, SockaddrUn* address, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int listen(int fd, int backlog);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int connect(int fd, SockaddrUn* address, int length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint sendmsg(int fd, MessageHeader* message, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint recvmsg(int fd, MessageHeader* message, int flags);

    /// <summary>The listening socket, or -1 with errno set.</summary>
    public static int Listen(string path) =>
        Open(path, static (fd, address) =>
            bind(fd, (SockaddrUn*)address, sizeof(SockaddrUn)) == 0 ? listen(fd, MaxWaiting) : -1
        );

    /// <summary>The connected socket, or -1 with errno set.</summary>
    public static int Connect(string path) =>
        Open(path, static (fd, address) => connect(fd, (SockaddrUn*)address, sizeof(SockaddrUn)));

    private static int Open(string path, Func<int, nint, int> use)
    {
        SockaddrUn address = new() { Family = AF_UNIX };
        // The rest stays zero, so the path ends with a NUL.
        Encoding.UTF8.GetBytes(path, new Span<byte>(address.Path, MaxPath - 1));
        int fd = Native.socket(AF_UNIX, SOCK_STREAM | Native.SOCK_CLOEXEC, 0);
        if (fd < 0 || use(fd, (nint)(&address)) == 0)
            return fd;
        int errno = Native.Errno;
        Native.close(fd);
        Marshal.SetLastPInvokeError(errno);
        return -1;
    }

    /// <summary>Gives the other side its own copy of <paramref name="file"/>. False if it is gone.</summary>
    public static bool SendFile(int socket, int file)
    {
        byte data = 0; // a file can't go without at least one byte
        IoVec vector = new() { Base = &data, Length = 1 };
        FileMessage control = new()
        {
            Length = FileMessageLength,
            Level = SOL_SOCKET,
            Type = SCM_RIGHTS,
            File = file,
        };
        MessageHeader message = Header(&vector, &control);
        nint sent;
        while ((sent = sendmsg(socket, &message, MSG_NOSIGNAL)) < 0 && Native.Errno == Native.EINTR)
        { }
        return sent == 1;
    }

    /// <summary>Waits for <see cref="SendFile"/>. Returns the file, or -1 if the other side is gone.</summary>
    public static int ReceiveFile(int socket)
    {
        byte data;
        IoVec vector = new() { Base = &data, Length = 1 };
        FileMessage control = new();
        MessageHeader message = Header(&vector, &control);
        nint received;
        while (
            (received = recvmsg(socket, &message, MSG_CMSG_CLOEXEC)) < 0
            && Native.Errno == Native.EINTR
        ) { }
        return
            received == 1
            && message.ControlLength >= FileMessageLength
            && control is { Level: SOL_SOCKET, Type: SCM_RIGHTS }
            ? control.File
            : -1;
    }

    private static MessageHeader Header(IoVec* data, FileMessage* control) =>
        new()
        {
            Data = data,
            DataCount = 1,
            Control = control,
            ControlLength = (nuint)sizeof(FileMessage),
        };
}
