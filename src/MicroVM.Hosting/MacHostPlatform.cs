using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MicroVM.Hosting;

[SupportedOSPlatform("macos")]
internal sealed unsafe partial class MacHostPlatform : IHostPlatform
{
    public HostCheck CheckHost() => MacHostChecks.Evaluate(GatherFacts());

    internal static MacHostFacts GatherFacts() =>
        new(
            RuntimeInformation.ProcessArchitecture is Architecture.Arm64,
            Environment.OSVersion.Version,
            SysctlInt("kern.hv_support") == 1
        );

    public long TotalMemoryBytes =>
        SysctlLong("hw.memsize")
        ?? throw new InvalidOperationException("sysctl hw.memsize failed.");

    public IHostConsole? OpenRawConsole() => UnixConsole.Open();

    public IHostInput OpenStandardInput() => new UnixStandardInput();

    public string CreatePrivateDirectory() =>
        UnixHost.CreatePrivateDirectory(
            "The folder is under the user's local data folder (~/Library/Application Support): use a shorter user name or home folder."
        );

    /// <summary>Temporary disks that are open, for <see cref="StartContained"/> to hand to openvmm.</summary>
    static readonly List<SafeFileHandle> s_disks = [];
    static readonly Lock s_disksLock = new();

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
        string path = HostPlatformCommon.NewTempFilePath(directory);
        FileStream file = new(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }
        );
        try
        {
            File.Delete(path);
            HostPlatformCommon.SetLength(file, size, directory);
            lock (s_disksLock)
            {
                s_disks.RemoveAll(h => h.IsClosed);
                s_disks.Add(file.SafeFileHandle);
            }
            return new HostTempFile(file, $"/dev/fd/{file.SafeFileHandle.DangerousGetHandle()}");
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// .NET opens every file close-on-exec. The open temporary disks lose that flag while openvmm starts, so it
    /// inherits them; a process the app starts at the same moment may inherit them too, which only keeps their space
    /// in use until it exits.
    /// </summary>
    public Process StartContained(ProcessStartInfo startInfo)
    {
        lock (s_disksLock)
        {
            // A disk is closed when its VM is disposed; the list forgets it here.
            s_disks.RemoveAll(h => h.IsClosed);
            List<SafeFileHandle> held = [];
            try
            {
                foreach (SafeFileHandle disk in s_disks)
                {
                    // The number can't be reused while it is shared. A disk closed since the line above is skipped.
                    bool added = false;
                    try
                    {
                        disk.DangerousAddRef(ref added);
                    }
                    catch (ObjectDisposedException) { }
                    if (!added)
                        continue;
                    held.Add(disk);
                    SetCloseOnExec(disk, false);
                }
                return UnixHost.StartContained(startInfo);
            }
            finally
            {
                foreach (SafeFileHandle disk in held)
                {
                    SetCloseOnExec(disk, true);
                    disk.DangerousRelease();
                }
            }
        }
    }

    /// <summary>
    /// FIOCLEX and FIONCLEX take no argument. fcntl(F_SETFD) would need its third, variadic, argument on the stack,
    /// which a P/Invoke doesn't put there on arm64 macOS.
    /// </summary>
    static void SetCloseOnExec(SafeFileHandle file, bool on)
    {
        const nuint FioClex = 0x20006601; // _IO('f', 1)
        const nuint FioNClex = 0x20006602; // _IO('f', 2)
        int fd = (int)file.DangerousGetHandle();
        if (ioctl(fd, on ? FioClex : FioNClex) < 0)
            throw new IOException(
                $"ioctl on temporary disk descriptor {fd} failed (errno {Marshal.GetLastPInvokeError()})."
            );
    }

    public string ResolveShareRoot(string hostPath) => UnixHost.ResolveShareRoot(hostPath);

    public string GetShareRootForVmm(string hostPath) => hostPath;

    public string GetShareMountOptions(string hostPath, bool readOnly) =>
        UnixHost.GetShareMountOptions(readOnly);

    static int? SysctlInt(string name)
    {
        int value = 0;
        nuint size = sizeof(int);
        return sysctlbyname(name, &value, &size, null, 0) == 0 ? value : null;
    }

    static long? SysctlLong(string name)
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
