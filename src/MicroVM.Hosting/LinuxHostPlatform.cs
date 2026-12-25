using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MicroVM.Hosting;

[SupportedOSPlatform("linux")]
internal sealed class LinuxHostPlatform : IHostPlatform
{
    const UnixFileMode OwnerOnly =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public HostCheck CheckHost() => LinuxHostChecks.Evaluate(GatherFacts());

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

    public IHostConsole? OpenRawConsole() => LinuxConsole.Open();

    public IHostInput OpenStandardInput() => new LinuxStandardInput();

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
    static (string? Module, bool On) ProbeNested()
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

    static KvmAccess ProbeKvm()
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

    public string CreatePrivateDirectory()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create
            ),
            "microvm",
            "r"
        );
        Directory.CreateDirectory(root, OwnerOnly);
        // Mode 0700 at creation, not after: no moment when another user could open it.
        return HostPlatformCommon.CreateUniqueDirectory(
            root,
            dir => Directory.CreateDirectory(dir, OwnerOnly),
            "The folder is under the user's local data folder (XDG_DATA_HOME or ~/.local/share): use a shorter one."
        );
    }

    /// <summary>
    /// PR_SET_PDEATHSIG fires when the starting thread exits, not the process, so openvmm watches its stdin instead
    /// (--quit-on-stdin-eof, patch 0002): we hold the only write end, so it sees EOF however we end and tears the VM
    /// down. The patch also puts openvmm in its own process group, so a terminal's Ctrl+C reaches only us.
    /// </summary>
    public Process StartContained(ProcessStartInfo startInfo)
    {
        HostPlatformCommon.RequireRedirectedStdin(startInfo);
        startInfo.UseShellExecute = false;
        EnsureExecutable(startInfo.FileName);
        return Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
    }

    /// <summary>
    /// openvmm can arrive without execute permission, for example from git. If the owner lacks it, adds it for whoever
    /// may read the file, as chmod +x does.
    /// </summary>
    internal static void EnsureExecutable(string path)
    {
        UnixFileMode mode = File.GetUnixFileMode(path);
        if (mode.HasFlag(UnixFileMode.UserExecute))
            return;
        UnixFileMode executable = mode | UnixFileMode.UserExecute;
        if (mode.HasFlag(UnixFileMode.GroupRead))
            executable |= UnixFileMode.GroupExecute;
        if (mode.HasFlag(UnixFileMode.OtherRead))
            executable |= UnixFileMode.OtherExecute;
        try
        {
            File.SetUnixFileMode(path, executable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"{path} has no execute permission, and adding it failed ({e.Message}). Run: chmod +x \"{path}\"",
                e
            );
        }
    }

    public string ResolveShareRoot(string hostPath)
    {
        string full = HostPlatformCommon.GetFullPath(hostPath);
        HostPlatformCommon.RequireDirectory(full);
        return full.Length > 1 ? Path.TrimEndingDirectorySeparator(full) : full;
    }

    public string GetShareRootForVmm(string hostPath) => hostPath;

    /// <summary>
    /// Only <c>ro</c>. <c>metadata</c> stores Linux modes in NTFS extended attributes on Windows; on a Linux host the
    /// file system has real modes and owners.
    /// </summary>
    public string GetShareMountOptions(string hostPath, bool readOnly) => readOnly ? "ro" : "";
}
