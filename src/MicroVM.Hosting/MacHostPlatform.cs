using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MicroVM.Hosting;

[SupportedOSPlatform("macos")]
internal sealed unsafe partial class MacHostPlatform : IHostPlatform
{
    /// <summary>Temporary disks that are open, by their path, for <see cref="StartContained"/> to hand to openvmm.</summary>
    private static readonly List<(string Path, SafeFileHandle Handle)> s_disks = [];

    private static readonly Lock s_disksLock = new();

    public string RuntimeId => "osx-arm64";

    public string OpenVmmFileName => "openvmm";

    public long TotalMemoryBytes =>
        SysctlLong("hw.memsize")
        ?? throw new InvalidOperationException("sysctl hw.memsize failed.");

    public HostCheck CheckHost() => MacHostChecks.Evaluate(GatherFacts());

    public void CreateUserDirectory(string path) => UnixHost.CreateUserDirectory(path);

    public void CreateClosedDirectory(string path) => UnixHost.CreateClosedDirectory(path);

    /// <summary>
    /// .NET sets SO_REUSEADDR when it binds a socket created as Tcp, and OpenVMM doesn't on macOS. Unspecified gives the
    /// same socket without it.
    /// </summary>
    public Socket CreateTcpSocket(AddressFamily family) =>
        new(family, SocketType.Stream, ProtocolType.Unspecified);

    public string? DescribePortError(SocketError error) => UnixHost.DescribePortError(error);

    public IHostConsole? OpenRawConsole() => UnixConsole.Open();

    public IHostInput OpenStandardInput() => new UnixStandardInput();

    public string CreatePrivateDirectory() =>
        UnixHost.CreatePrivateDirectory(
            "The folder is under the user's local data folder (~/Library/Application Support): use a shorter user name or home folder."
        );

    /// <summary>
    /// The file loses its name at once, as on Linux, so nothing is left to delete however the app ends. macOS has no
    /// /proc to reach it through, so openvmm inherits the descriptor (<see cref="StartContained"/>) and opens it as
    /// /dev/fd/N, the same number in both processes.
    /// </summary>
    public HostTempFile CreateTempFile(string directory, long size)
    {
        // FAT and exFAT would write out every zero, and HFS+ has no sparse files.
        if (new DriveInfo(directory).DriveFormat is "msdos" or "exfat" or "hfs")
            throw HostPlatformCommon.NoSparseFiles(directory);
        FileStream file = UnixHost.CreateUnnamedFile(directory, size);
        string fdPath = $"/dev/fd/{file.SafeFileHandle.DangerousGetHandle()}";
        lock (s_disksLock)
        {
            s_disks.RemoveAll(d => d.Handle.IsClosed);
            s_disks.Add((fdPath, file.SafeFileHandle));
        }
        return new HostTempFile(file, fdPath);
    }

    /// <summary>
    /// .NET opens every file close-on-exec. The VM's temporary disk loses that flag while its openvmm starts, so that
    /// openvmm inherits it. Every openvmm starts under the lock, so none inherits another VM's disk; a process the app
    /// starts at the same moment may, which only keeps the disk's space in use until that process exits.
    /// </summary>
    public Process StartContained(ProcessStartInfo startInfo, string? tempFilePath)
    {
        lock (s_disksLock)
        {
            if (tempFilePath is null)
                return UnixHost.StartContained(startInfo);
            // A disk is closed when its VM is disposed; the list forgets it here.
            s_disks.RemoveAll(d => d.Handle.IsClosed);
            SafeFileHandle? disk = s_disks.Find(d => d.Path == tempFilePath).Handle;
            // The number can't be reused while it is shared.
            bool added = false;
            try
            {
                disk?.DangerousAddRef(ref added);
            }
            catch (ObjectDisposedException) { }
            if (disk is null || !added)
                throw new InvalidOperationException(
                    $"The temporary file {tempFilePath} is closed."
                );
            try
            {
                SetCloseOnExec(disk, false);
                return UnixHost.StartContained(startInfo);
            }
            finally
            {
                // Restoring the flag can't fail on an open descriptor; if it did, the descriptor would only stay
                // inheritable, so that is no reason to lose the process or the error that ended the start.
                try
                {
                    SetCloseOnExec(disk, true);
                }
                catch (IOException) { }
                disk.DangerousRelease();
            }
        }
    }

    public string ResolveShareRoot(string hostPath) => UnixHost.ResolveShareRoot(hostPath);

    public string GetShareRootForVmm(string hostPath) => hostPath;

    public string GetShareMountOptions(string hostPath, bool readOnly) =>
        UnixHost.GetShareMountOptions(readOnly);

    internal static MacHostFacts GatherFacts() =>
        new(
            RuntimeInformation.ProcessArchitecture is Architecture.Arm64,
            SysctlInt("sysctl.proc_translated") == 1,
            Environment.OSVersion.Version,
            SysctlInt("kern.hv_support") == 1
        );

    /// <summary>
    /// FIOCLEX and FIONCLEX take no argument. fcntl(F_SETFD) would need its third, variadic, argument on the stack,
    /// which a P/Invoke doesn't put there on arm64 macOS.
    /// </summary>
    private static void SetCloseOnExec(SafeFileHandle file, bool on)
    {
        const nuint FioClex = 0x20006601; // _IO('f', 1)
        const nuint FioNClex = 0x20006602; // _IO('f', 2)
        int fd = (int)file.DangerousGetHandle();
        if (ioctl(fd, on ? FioClex : FioNClex) < 0)
            throw new IOException(
                $"ioctl on temporary disk descriptor {fd} failed (errno {Marshal.GetLastPInvokeError()})."
            );
    }

    private static int? SysctlInt(string name)
    {
        int value = 0;
        nuint size = sizeof(int);
        return sysctlbyname(name, &value, &size, null, 0) == 0 ? value : null;
    }

    private static long? SysctlLong(string name)
    {
        long value = 0;
        nuint size = sizeof(long);
        return sysctlbyname(name, &value, &size, null, 0) == 0 ? value : null;
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sysctlbyname(
        string name,
        void* value,
        nuint* size,
        void* newValue,
        nuint newSize
    );

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(int fd, nuint request);
}
