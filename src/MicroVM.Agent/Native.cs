using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.Agent;

/// <summary>libc calls the agent needs. Bound statically (DirectPInvoke). Never fork, waitpid or SIGCHLD (SPEC section 8).</summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class Native
{
    public const uint MS_NOSUID = 2, MS_NODEV = 4, MS_NOEXEC = 8;
    public const int O_RDWR = 2, O_NOCTTY = 0x100, O_CLOEXEC = 0x80000;
    public const ulong TIOCSCTTY = 0x540E;
    public const int SIGPIPE = 13, SIG_SETMASK = 2;
    public const int EEXIST = 17, EBUSY = 16;
    public const uint RB_POWER_OFF = 0x4321FEDC;

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mount(string? source, string target, string? fstype, ulong flags, string? data);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mkdir(string path, uint mode);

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
    public static partial nint signal(int sig, nint handler);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int sigprocmask(int how, ulong* set, ulong* old);

    [LibraryImport("libc", SetLastError = true)]
    public static partial int execve(byte* path, byte** argv, byte** envp);

    [LibraryImport("libc", SetLastError = true)]
    public static partial void sync();

    [LibraryImport("libc", SetLastError = true)]
    public static partial int reboot(uint cmd);

    public static int Errno => Marshal.GetLastPInvokeError();

    public static string ErrnoText(int errno) => Marshal.GetPInvokeErrorMessage(errno);

    /// <summary>execve with managed strings. Only returns on failure, with errno.</summary>
    public static int Exec(string path, IReadOnlyList<string> argv, IReadOnlyList<string> env)
    {
        var allocs = new List<nint>();
        try
        {
            byte* Utf8(string s) { var p = (byte*)Marshal.StringToCoTaskMemUTF8(s); allocs.Add((nint)p); return p; }
            var argvp = (byte**)NativeMemory.AllocZeroed((nuint)(argv.Count + 1), (nuint)sizeof(nint));
            var envp = (byte**)NativeMemory.AllocZeroed((nuint)(env.Count + 1), (nuint)sizeof(nint));
            for (var i = 0; i < argv.Count; i++) argvp[i] = Utf8(argv[i]);
            for (var i = 0; i < env.Count; i++) envp[i] = Utf8(env[i]);
            execve(Utf8(path), argvp, envp);
            var errno = Errno;
            NativeMemory.Free(argvp);
            NativeMemory.Free(envp);
            return errno;
        }
        finally
        {
            foreach (var p in allocs) Marshal.FreeCoTaskMem(p);
        }
    }
}
