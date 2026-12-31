using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MicroVM.Hosting;

[SupportedOSPlatform("linux")]
internal sealed partial class LinuxHostPlatform : IHostPlatform
{
    public string RuntimeId =>
        RuntimeInformation.ProcessArchitecture is Architecture.Arm64 ? "linux-arm64" : "linux-x64";

    public string OpenVmmFileName => "openvmm";

    /// <summary>The first line of /proc/meminfo: "MemTotal:       16285356 kB".</summary>
    public long TotalMemoryBytes
    {
        get
        {
            string total = File.ReadLines("/proc/meminfo").First();
            string kilobytes = total.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
            return long.Parse(kilobytes, CultureInfo.InvariantCulture) * 1024;
        }
    }

    public HostCheck CheckHost() => LinuxHostChecks.Evaluate(GatherFacts());

    public void CreateUserDirectory(string path) => UnixHost.CreateUserDirectory(path);

    public void CreateClosedDirectory(string path) => UnixHost.CreateClosedDirectory(path);

    /// <summary>.NET sets SO_REUSEADDR when it binds this, as OpenVMM does on Linux (patch 0010).</summary>
    public Socket CreateTcpSocket(AddressFamily family) =>
        new(family, SocketType.Stream, ProtocolType.Tcp);

    public string? DescribePortError(SocketError error) => UnixHost.DescribePortError(error);

    public IHostConsole? OpenRawConsole() => UnixConsole.Open();

    public IHostInput OpenStandardInput() => new UnixStandardInput();

    public string CreatePrivateDirectory() =>
        UnixHost.CreatePrivateDirectory(
            "The folder is under the user's local data folder (XDG_DATA_HOME or ~/.local/share): use a shorter one."
        );

    /// <summary>
    /// The file loses its name at once, so nothing is left to delete. openvmm opens it through this process's
    /// descriptor.
    /// </summary>
    public HostTempFile CreateTempFile(string directory, long size)
    {
        // Without this, openvmm is refused when it opens the file, unless it runs as root.
        const int PrGetDumpable = 3;
        if (prctl(PrGetDumpable, 0, 0, 0, 0) != 1 && !Environment.IsPrivilegedProcess)
            throw new IOException(
                "Linux doesn't let openvmm open files of this app, because the app has file capabilities (setcap) or has made itself non-dumpable."
            );
        // FAT and exFAT would write out every zero.
        if (new DriveInfo(directory).DriveFormat is "exfat" or "vfat" or "msdos")
            throw HostPlatformCommon.NoSparseFiles(directory);
        FileStream file;
        try
        {
            file = UnixHost.CreateUnnamedFile(directory, size);
        }
        catch (FileNotFoundException e)
        {
            throw new IOException(
                $"The drive of '{directory}' can't keep an open file without a name. Use a folder on a local Linux file system, such as ext4.",
                e
            );
        }
        nint descriptor = file.SafeFileHandle.DangerousGetHandle();
        return new HostTempFile(file, $"/proc/{Environment.ProcessId}/fd/{descriptor}");
    }

    /// <summary>Not PR_SET_PDEATHSIG: it fires when the starting thread exits, not the process.</summary>
    public Process StartContained(ProcessStartInfo startInfo, string? tempFilePath) =>
        UnixHost.StartContained(startInfo);

    public string ResolveShareRoot(string hostPath) => UnixHost.ResolveShareRoot(hostPath);

    public string GetShareRootForVmm(string hostPath) => hostPath;

    public string GetShareMountOptions(string hostPath, bool readOnly) =>
        UnixHost.GetShareMountOptions(readOnly);

    internal static LinuxHostFacts GatherFacts()
    {
        bool x64 = RuntimeInformation.ProcessArchitecture is Architecture.X64;
        (string? module, bool nestedOn) = x64 ? ProbeNested() : (null, false);
        return new(
            x64 || RuntimeInformation.ProcessArchitecture is Architecture.Arm64,
            ProbeKvm(),
            Environment.UserName,
            x64,
            module,
            nestedOn
        );
    }

    /// <summary>The loaded KVM vendor module and its <c>nested</c> parameter ("Y" on Intel, "1" on AMD).</summary>
    private static (string? Module, bool On) ProbeNested()
    {
        foreach (string module in (string[])["kvm_intel", "kvm_amd"])
        {
            string path = $"/sys/module/{module}/parameters/nested";
            if (!File.Exists(path))
                continue;
            try
            {
                string value = File.ReadAllText(path).Trim();
                return (module, value is "Y" or "y" or "1");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return (module, false);
            }
        }
        return (null, false);
    }

    private static KvmAccess ProbeKvm()
    {
        if (!File.Exists("/dev/kvm"))
            return KvmAccess.Missing;
        try
        {
            using SafeFileHandle h = File.OpenHandle(
                "/dev/kvm",
                FileMode.Open,
                FileAccess.ReadWrite
            );
            return KvmAccess.Available;
        }
        catch (UnauthorizedAccessException)
        {
            return KvmAccess.AccessDenied;
        }
        catch (IOException)
        {
            return KvmAccess.Unusable; // ENODEV: the module is loaded, but the CPU or firmware doesn't allow it
        }
    }

    [LibraryImport("libc")]
    private static partial int prctl(int option, nuint a, nuint b, nuint c, nuint d);
}
