namespace MicroVM.Agent;

/// <summary>libc calls the agent needs. Bound statically (DirectPInvoke). Never fork, waitpid or SIGCHLD (SPEC section 8).</summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class Native
{
    public const uint MS_RDONLY = 1,
        MS_NOSUID = 2,
        MS_NODEV = 4,
        MS_NOEXEC = 8,
        MS_REMOUNT = 32,
        MS_BIND = 4096;
    public const int O_RDWR = 2,
        O_NOCTTY = 0x100,
        O_EXCL = 0x80,
        O_NONBLOCK = 0x800,
        O_CLOEXEC = 0x80000,
        O_WRONLY = 1,
        O_PATH = 0x200000;

    // The same numbers on x86_64 and arm64.
    public const ulong TCGETS = 0x5401,
        TCSETS = 0x5402,
        TIOCSCTTY = 0x540E,
        TIOCSWINSZ = 0x5414,
        TIOCGPTN = 0x80045430,
        TIOCSPTLCK = 0x40045431;

    public const int SIGKILL = 9,
        SIGTERM = 15,
        SIG_SETMASK = 2;
    public const int ENOENT = 2,
        ESRCH = 3,
        EINTR = 4,
        EIO = 5,
        ENOEXEC = 8,
        EAGAIN = 11,
        ENOMEM = 12,
        EACCES = 13,
        EBUSY = 16,
        EEXIST = 17,
        ENOTDIR = 20,
        ENFILE = 23,
        EMFILE = 24,
        EPIPE = 32,
        ECONNABORTED = 103,
        ENOBUFS = 105;
    public const uint RB_POWER_OFF = 0x4321FEDC;
    public const int CLOCK_REALTIME = 0;
    public const int SOCK_CLOEXEC = 0x80000;
    public const uint Mode755 = 0x1ED; // 0755, rwxr-xr-x
    public const int MNT_DETACH = 2;

    public const ulong RESOLVE_NO_MAGICLINKS = 0x02,
        RESOLVE_IN_ROOT = 0x10;

    public const uint IUTF8 = 0x4000;

    // The mount API: the same numbers on x86_64 and arm64.
    private const long SYS_move_mount = 429,
        SYS_fsopen = 430,
        SYS_fsconfig = 431,
        SYS_fsmount = 432;

    private const uint FSOPEN_CLOEXEC = 1,
        FSMOUNT_CLOEXEC = 1,
        FSCONFIG_SET_FLAG = 0,
        FSCONFIG_SET_STRING = 1,
        FSCONFIG_CMD_CREATE = 6,
        MOUNT_ATTR_RDONLY = 1,
        MOVE_MOUNT_F_EMPTY_PATH = 4,
        MOVE_MOUNT_T_EMPTY_PATH = 0x40;

    private const short POLLIN = 1,
        POLLOUT = 4;

    /// <summary>arm64 has its own value (arch/arm64/include/uapi/asm/fcntl.h); x86_64 uses the generic one.</summary>
    public static int O_DIRECTORY => IsArm64 ? 0x4000 : 0x10000;

    /// <summary>The serial console: PL011 on arm64, 16550 on x86_64.</summary>
    public static string SerialConsole => IsArm64 ? "/dev/ttyAMA0" : "/dev/ttyS0";

    public static int Errno => Marshal.GetLastPInvokeError();

    private static bool IsArm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    // Not musl's functions: those interrupt every thread of the process and wait for it, which adds about 0.2 ms to each
    // command. These change only the calling thread, which is enough for the launcher: its execve ends the others.

    public static int SetThreadGroups(uint[] groups)
    {
        fixed (uint* list = groups)
            return (int)syscall(IsArm64 ? 159 : 116, groups.Length, (long)list, 0, 0);
    }

    public static int SetThreadGid(uint gid) => (int)syscall(IsArm64 ? 144 : 106, gid, 0, 0, 0);

    public static int SetThreadUid(uint uid) => (int)syscall(IsArm64 ? 146 : 105, uid, 0, 0, 0);

    /// <summary>How many files this process, and those it starts, may have open. Returns 0, or -1 with an errno.</summary>
    public static int SetOpenFileLimit(ulong soft, ulong hard)
    {
        const int RLIMIT_NOFILE = 7;
        RLimit limit = new() { Soft = soft, Hard = hard };
        return setrlimit(RLIMIT_NOFILE, &limit);
    }

    /// <summary>
    /// .NET ignores SIGPIPE (and more) and may block signals, and execve keeps both: reset all, and unblock everything.
    /// </summary>
    public static void ResetSignalsForExec()
    {
        ResetAllSignals();
        ulong empty = 0;
        sigprocmask(SIG_SETMASK, &empty, null);
    }

    /// <summary>Signal a process group; if it doesn't exist yet (the launcher hasn't called setsid), the process itself.</summary>
    public static void SignalGroup(int pid, int sig)
    {
        if (kill(-pid, sig) != 0 && Errno == ESRCH)
            kill(pid, sig);
    }

    /// <summary>
    /// Kills what is left of a process group whose leader has been reaped. The kernel reuses the leader's pid only once
    /// the group is empty, so if a process has that pid, the group is gone and the number belongs to someone else.
    /// </summary>
    public static void KillOrphanedGroup(int leader)
    {
        if (kill(leader, 0) != 0)
            kill(-leader, SIGKILL);
    }

    /// <summary>openat2(2). Returns the fd, or -1 with errno set.</summary>
    public static int OpenAt2(int dirfd, string path, int flags, ulong resolve)
    {
        const long SYS_openat2 = 437; // the same on x86_64 and arm64
        OpenHow how = new() { Flags = (ulong)(uint)flags, Resolve = resolve };
        fixed (byte* p = CString(path))
            return (int)syscall(SYS_openat2, dirfd, (long)p, (long)&how, sizeof(OpenHow));
    }

    /// <summary>
    /// Mounts virtio-fs share <paramref name="tag"/> on the directory <paramref name="targetFd"/> refers to, with the
    /// mount API (fsopen, fsmount, move_mount), so no path is resolved again. Returns null, or why it failed.
    /// </summary>
    public static string? MountVirtiofs(string tag, int targetFd, bool readOnly)
    {
        int fs;
        fixed (byte* type = CString("virtiofs"))
            fs = (int)syscall(SYS_fsopen, (long)type, FSOPEN_CLOEXEC, 0, 0);
        if (fs < 0)
            return MountFailure("fsopen");
        try
        {
            return CreateFileSystem(fs, tag, readOnly) ?? AttachMount(fs, targetFd, readOnly);
        }
        finally
        {
            close(fs);
        }
    }

    /// <summary>The owner of a path, from statx(2), whose layout is the same on every architecture.</summary>
    public static (uint Uid, uint Gid) Owner(string path)
    {
        long SYS_statx = IsArm64 ? 291 : 332;
        const int AT_FDCWD = -100;
        const uint STATX_UID = 0x8,
            STATX_GID = 0x10;
        byte* buf = stackalloc byte[256]; // struct statx
        long r;
        fixed (byte* p = CString(path))
            r = syscall5(SYS_statx, AT_FDCWD, (long)p, 0, STATX_UID | STATX_GID, (long)buf);
        if (r != 0)
            throw new InvalidOperationException($"statx {path} failed: {ErrnoText(Errno)}");
        return (*(uint*)(buf + 20), *(uint*)(buf + 24)); // stx_uid, stx_gid
    }

    /// <summary>What ps shows for the calling thread (comm), up to 15 bytes.</summary>
    public static void SetProcessName(string name)
    {
        const int PR_SET_NAME = 15;
        _ = prctl(PR_SET_NAME, name);
    }

    /// <summary>How many bytes a read of this pipe or terminal gives without waiting.</summary>
    public static int BytesWaiting(int fd)
    {
        const ulong FIONREAD = 0x541B;
        int count;
        return ioctlPtr(fd, FIONREAD, &count) == 0 ? count : 0;
    }

    /// <summary>Best effort: a pipe left at the default 64 KiB only moves data more slowly.</summary>
    public static void EnlargePipe(int fd)
    {
        const int F_SETPIPE_SZ = 1031;
        _ = fcntl(fd, F_SETPIPE_SZ, 1024 * 1024);
    }

    /// <summary>Write to the serial console with plain syscalls: no FileStream seeking or locking on a tty.</summary>
    public static void WriteConsole(string text)
    {
        int fd = open("/dev/console", O_WRONLY | O_NOCTTY | O_CLOEXEC);
        if (fd < 0)
            return;
        try
        {
            _ = WriteAll(fd, Encoding.UTF8.GetBytes(text));
        }
        finally
        {
            close(fd);
        }
    }

    /// <summary>
    /// Returns 0, or the errno after writing as much as possible. Waits where needed, also on a file that another program
    /// made non-blocking, as some do with a terminal they share.
    /// </summary>
    public static int WriteAll(int fd, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* p = bytes)
        {
            nuint done = 0;
            while (done < (nuint)bytes.Length)
            {
                nint n = write(fd, p + done, (nuint)bytes.Length - done);
                if (n > 0)
                    done += (nuint)n;
                else if (n == 0)
                    return EIO; // never seen; trying again could go on forever
                else if (!CanRetry(fd, POLLOUT))
                    return Errno;
            }
        }
        return 0;
    }

    /// <summary>Waits for data. 0 at the end, or -1 with errno set.</summary>
    public static int Read(int fd, Span<byte> buffer)
    {
        fixed (byte* p = buffer)
        {
            nint n;
            while ((n = read(fd, p, (nuint)buffer.Length)) < 0 && CanRetry(fd, POLLIN)) { }
            return (int)n;
        }
    }

    public static int Accept(int listener, string what) => Accept(listener, what, null, null);

    /// <summary>
    /// Waits for a connection. When the guest is out of files or memory it tries again later: failing would end PID 1, and
    /// with it the VM.
    /// </summary>
    public static int Accept(int listener, string what, void* address, int* length)
    {
        while (true)
        {
            int connection = accept4(listener, address, length, SOCK_CLOEXEC);
            if (connection >= 0)
                return connection;
            int errno = Errno;
            if (errno is EMFILE or ENFILE or ENOBUFS or ENOMEM)
            {
                WriteConsole($"microvm-agent: accept on {what}: {ErrnoText(errno)}; retrying\n");
                Thread.Sleep(500);
            }
            else if (errno is not (EINTR or ECONNABORTED))
                throw new InvalidOperationException($"accept on {what} failed: {ErrnoText(errno)}");
        }
    }

    /// <summary>A pipe that no child inherits. Its ends don't block.</summary>
    public static (int Read, int Write) Pipe()
    {
        int* fds = stackalloc int[2];
        if (pipe2(fds, O_CLOEXEC | O_NONBLOCK) != 0)
            throw new AgentException($"Could not create a pipe: {ErrnoText(Errno)}");
        return (fds[0], fds[1]);
    }

    public static string ErrnoText(int errno) => Marshal.GetPInvokeErrorMessage(errno);

    /// <summary>execve with managed strings. Only returns on failure, with errno.</summary>
    public static int Exec(string path, IReadOnlyList<string> argv, IReadOnlyList<string> env)
    {
        nint[] allocs = new nint[argv.Count + env.Count + 1]; // every string, and the path
        int allocated = 0;
        try
        {
            byte* Utf8(string s)
            {
                byte* p = (byte*)Marshal.StringToCoTaskMemUTF8(s);
                allocs[allocated++] = (nint)p;
                return p;
            }
            byte** argvp = (byte**)
                NativeMemory.AllocZeroed((nuint)(argv.Count + 1), (nuint)sizeof(nint));
            byte** envp = (byte**)
                NativeMemory.AllocZeroed((nuint)(env.Count + 1), (nuint)sizeof(nint));
            for (int i = 0; i < argv.Count; i++)
                argvp[i] = Utf8(argv[i]);
            for (int i = 0; i < env.Count; i++)
                envp[i] = Utf8(env[i]);
            execve(Utf8(path), argvp, envp);
            int errno = Errno;
            NativeMemory.Free(argvp);
            NativeMemory.Free(envp);
            return errno;
        }
        finally
        {
            foreach (nint p in allocs.AsSpan(0, allocated))
                Marshal.FreeCoTaskMem(p);
        }
    }

    /// <summary>
    /// Set every signal to its default action. execve keeps ignored signals ignored, and the .NET runtime ignores some
    /// (SIGPIPE, and 34 on musl). musl refuses to touch 32-34, so this calls rt_sigaction directly.
    /// </summary>
    private static void ResetAllSignals()
    {
        long SYS_rt_sigaction = IsArm64 ? 134 : 13;
        KernelSigaction act = new(); // SIG_DFL, no flags, empty mask
        for (int sig = 1; sig <= 64; sig++)
        {
            if (
                sig is SIGKILL or 19 /* SIGSTOP */
            )
                continue;
            syscall(SYS_rt_sigaction, sig, (long)&act, 0, sizeof(ulong));
        }
    }

    /// <summary>Configures the fsopen context <paramref name="fs"/> and creates its file system. null on success.</summary>
    private static string? CreateFileSystem(int fs, string tag, bool readOnly)
    {
        fixed (
            byte* source = CString("source"),
                name = CString(tag),
                ro = CString("ro")
        )
        {
            if (syscall5(SYS_fsconfig, fs, FSCONFIG_SET_STRING, (long)source, (long)name, 0) != 0)
                return MountFailure("fsconfig source");
            if (readOnly && syscall5(SYS_fsconfig, fs, FSCONFIG_SET_FLAG, (long)ro, 0, 0) != 0)
                return MountFailure("fsconfig ro");
            if (syscall5(SYS_fsconfig, fs, FSCONFIG_CMD_CREATE, 0, 0, 0) != 0)
                return MountFailure("fsconfig create");
            return null;
        }
    }

    /// <summary>Makes a mount of the created file system and moves it onto the target. null on success.</summary>
    private static string? AttachMount(int fs, int targetFd, bool readOnly)
    {
        int mnt = (int)syscall(
            SYS_fsmount,
            fs,
            FSMOUNT_CLOEXEC,
            readOnly ? MOUNT_ATTR_RDONLY : 0,
            0
        );
        if (mnt < 0)
            return MountFailure("fsmount");
        try
        {
            const uint moveFlags = MOVE_MOUNT_F_EMPTY_PATH | MOVE_MOUNT_T_EMPTY_PATH;
            fixed (byte* empty = CString(""))
            {
                if (
                    syscall5(SYS_move_mount, mnt, (long)empty, targetFd, (long)empty, moveFlags)
                    != 0
                )
                    return MountFailure("move_mount");
            }
            return null;
        }
        finally
        {
            close(mnt);
        }
    }

    private static byte[] CString(string s) => Encoding.UTF8.GetBytes(s + "\0");

    /// <summary>Call right after the failed syscall, before anything overwrites errno.</summary>
    private static string MountFailure(string step)
    {
        int errno = Errno;
        return $"{step}: {ErrnoText(errno)} (errno {errno})";
    }

    /// <summary>After a failed read or write: false for a real error, which stays in errno.</summary>
    private static bool CanRetry(int fd, short events)
    {
        if (Errno == EINTR)
            return true;
        if (Errno != EAGAIN)
            return false;
        PollFd wait = new() { File = fd, Events = events };
        _ = poll(&wait, 1, -1);
        return true;
    }

    [LibraryImport("libc", SetLastError = true)]
    public static partial int socket(int domain, int type, int protocol);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int kill(int pid, int sig);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int sethostname(byte* name, nuint len);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int clock_settime(int clock, Timespec* ts);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mount(
        string? source,
        string target,
        string? fstype,
        ulong flags,
        string? data
    );

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mkdir(string path, uint mode);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int link(string existing, string path);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mkdirat(int dirfd, string path, uint mode);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int umount2(string target, int flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chown(string path, uint uid, uint gid);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int fchown(int fd, uint uid, uint gid);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chroot(string path);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int chdir(string path);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int setsid();

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int open(string path, int flags);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int ioctl(int fd, ulong request, int arg);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int dup2(int oldfd, int newfd);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    public static partial nint write(int fd, byte* buf, nuint count);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    public static partial int ioctlPtr(int fd, ulong request, void* arg);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int sigprocmask(int how, ulong* set, ulong* old);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int execve(byte* path, byte** argv, byte** envp);

    [LibraryImport("libc", SetLastError = true)]
    public static partial void sync();

    [LibraryImport("libc", SetLastError = true)]
    public static partial int reboot(uint cmd);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setrlimit(int resource, RLimit* limit);

    [LibraryImport("libc", SetLastError = true)]
    private static partial long syscall(long number, long a1, long a2, long a3, long a4);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long syscall5(long number, long a1, long a2, long a3, long a4, long a5);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int prctl(int option, string value);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int fcntl(int fd, int command, int arg);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int poll(PollFd* files, nuint count, int timeoutMs);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint read(int fd, byte* buf, nuint count);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int accept4(int fd, void* address, int* length, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int pipe2(int* fds, int flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    /// <summary>The kernel's struct for TCGETS and TCSETS, 36 bytes. musl's own struct termios is larger.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Termios
    {
        public uint InputFlags;
        public uint OutputFlags;
        public uint ControlFlags;
        public uint LocalFlags;
        public byte LineDiscipline;
        public fixed byte ControlCharacters[19];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WinSize
    {
        public ushort Rows;
        public ushort Columns;
        public ushort XPixels;
        public ushort YPixels;
    }

    private struct RLimit
    {
        public ulong Soft;
        public ulong Hard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KernelSigaction
    {
        public nint Handler;
        public ulong Flags;
        public nint Restorer;
        public ulong Mask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        public ulong Flags;
        public ulong Mode;
        public ulong Resolve;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int File;
        public short Events;
        public short Result;
    }
}
