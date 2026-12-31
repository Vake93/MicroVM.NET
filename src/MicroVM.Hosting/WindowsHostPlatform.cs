using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MicroVM.Hosting;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsHostPlatform : IHostPlatform
{
    private const uint PfVirtFirmwareEnabled = 21; // PF_VIRT_FIRMWARE_ENABLED
    private const int WHvCapabilityCodeHypervisorPresent = 0;
    private const int WHvCapabilityCodeProcessorFeaturesBanks = 0x1006;

    public string RuntimeId => "win-x64";

    public string OpenVmmFileName => "openvmm.exe";

    public unsafe long TotalMemoryBytes
    {
        get
        {
            MemoryStatus status = new() { Length = (uint)sizeof(MemoryStatus) };
            if (!GlobalMemoryStatusEx(&status))
                throw new Win32Exception();
            return (long)status.TotalPhysical;
        }
    }

    public HostCheck CheckHost() => WindowsHostChecks.Evaluate(GatherFacts());

    /// <summary>Windows profiles are private already.</summary>
    public void CreateUserDirectory(string path) => Directory.CreateDirectory(path);

    public void CreateClosedDirectory(string path) =>
        new DirectoryInfo(path).Create(PrivateDirectorySecurity());

    public Socket CreateTcpSocket(AddressFamily family) =>
        new(family, SocketType.Stream, ProtocolType.Tcp);

    /// <summary>Windows gives either error for a port in one of its reserved ranges.</summary>
    public string? DescribePortError(SocketError error) =>
        error is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
            ? "is already in use, or reserved by Windows"
            : null;

    public string CreatePrivateDirectory()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm",
            "r"
        );
        Directory.CreateDirectory(root);
        DirectorySecurity security = PrivateDirectorySecurity();
        return HostPlatformCommon.CreateUniqueDirectory(
            root,
            dir => new DirectoryInfo(dir).Create(security),
            "The folder is under the Windows Local AppData known folder (the LOCALAPPDATA variable doesn't change it): use a user profile with a shorter path, or redirect that folder."
        );
    }

    /// <summary>Windows deletes the file when the last handle to it closes: ours, or openvmm's if that one is later.</summary>
    public HostTempFile CreateTempFile(string directory, long size)
    {
        string path = HostPlatformCommon.NewTempFilePath(directory);
        FileSecurity security = new();
        MakePrivate(security, InheritanceFlags.None);
        FileStream file = new FileInfo(path).Create(
            FileMode.CreateNew,
            FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            FileShare.ReadWrite, // not Delete: nobody may remove or replace the file before openvmm opens it
            bufferSize: 1,
            FileOptions.DeleteOnClose,
            security
        );
        try
        {
            const uint FsctlSetSparse = 0x900C4;
            if (!DeviceIoControl(file.SafeFileHandle, FsctlSetSparse, 0, 0, 0, 0, out _, 0))
                throw HostPlatformCommon.NoSparseFiles(directory, new Win32Exception());
            HostPlatformCommon.SetLength(file, size, directory);
            return new HostTempFile(file, path);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// openvmm watches its stdin (--quit-on-stdin-eof, patch 0002): we hold the only write end, so it sees EOF however
    /// we end (Task Manager, a crash) and tears the VM down. Same as on Linux, so no job object.
    /// </summary>
    public Process StartContained(ProcessStartInfo startInfo, string? tempFilePath)
    {
        HostPlatformCommon.RequireRedirectedStdin(startInfo);
        HostPlatformCommon.LimitEnvironment(startInfo);
        // CreateNoWindow: Ctrl+C in the user's console must not reach the VMM before we can shut it down.
        startInfo.CreateNoWindow = true;
        startInfo.UseShellExecute = false;
        Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
        DisablePowerThrottling(process);
        return process;
    }

    public string ResolveShareRoot(string hostPath)
    {
        string full = StripLongPathPrefix(HostPlatformCommon.GetFullPath(hostPath));
        string root = GetLocalDriveRoot(hostPath, full);
        HostPlatformCommon.RequireDirectory(full);
        return full.Length > root.Length ? Path.TrimEndingDirectorySeparator(full) : full;
    }

    /// <summary>
    /// The \\?\ form. OpenVMM converts the root with RtlDosPathNameToNtPathName, which rejects paths over MAX_PATH
    /// unless they are spelled this way; files below the root are opened relative to its handle, with no limit.
    /// </summary>
    public string GetShareRootForVmm(string hostPath) =>
        hostPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? hostPath : @"\\?\" + hostPath;

    public string GetShareMountOptions(string hostPath, bool readOnly)
    {
        List<string> options = [];
        string? root = Path.GetPathRoot(Path.GetFullPath(hostPath));
        if (
            root is not null
            && string.Equals(
                new DriveInfo(root).DriveFormat,
                "NTFS",
                StringComparison.OrdinalIgnoreCase
            )
        )
            options.Add("metadata");
        if (readOnly)
            options.Add("ro");
        return string.Join(';', options);
    }

    public IHostConsole? OpenRawConsole() => WindowsConsole.Open();

    public IHostInput OpenStandardInput() => new WindowsStandardInput();

    internal static WindowsHostFacts GatherFacts()
    {
        int build = Environment.OSVersion.Version.Build;
        bool x64 = RuntimeInformation.OSArchitecture == Architecture.X64;
        (bool dll, bool present, bool nested) = ProbeHypervisorPlatform();
        // Only meaningful when no hypervisor runs: with one running, Windows may report it as off.
        bool firmware = present || IsProcessorFeaturePresent(PfVirtFirmwareEnabled);
        return new WindowsHostFacts(build, x64, dll, present, firmware, nested);
    }

    /// <summary>Loads WinHvPlatform.dll, if it is there, and asks it what the hypervisor offers.</summary>
    private static (bool DllPresent, bool Present, bool Nested) ProbeHypervisorPlatform()
    {
        if (
            !NativeLibrary.TryLoad(
                "WinHvPlatform.dll",
                typeof(WindowsHostPlatform).Assembly,
                DllImportSearchPath.System32,
                out nint handle
            )
        )
            return (false, false, false);
        try
        {
            if (!NativeLibrary.TryGetExport(handle, "WHvGetCapability", out nint fn))
                return (true, false, false);
            (bool present, bool nested) = QueryCapabilities(fn);
            return (true, present, nested);
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    /// <param name="getCapabilityFn">The address of WHvGetCapability.</param>
    private static unsafe (bool Present, bool Nested) QueryCapabilities(nint getCapabilityFn)
    {
        long value = 0;
        uint written = 0;
        delegate* unmanaged[Stdcall]<int, long*, uint, uint*, int> getCapability =
            (delegate* unmanaged[Stdcall]<int, long*, uint, uint*, int>)getCapabilityFn;
        int hr = getCapability(WHvCapabilityCodeHypervisorPresent, &value, sizeof(long), &written);
        bool present = hr >= 0 && value != 0;

        // WHV_PROCESSOR_FEATURES_BANKS: BanksCount, Reserved, Bank0, Bank1. NestedVirtSupport is bit 6 of Bank1.
        long* banks = stackalloc long[3];
        hr = getCapability(
            WHvCapabilityCodeProcessorFeaturesBanks,
            banks,
            3 * sizeof(long),
            &written
        );
        bool nested =
            present
            && hr >= 0
            && written >= 3 * sizeof(long)
            && (uint)banks[0] >= 2
            && (banks[2] & (1L << 6)) != 0;
        return (present, nested);
    }

    private static SecurityIdentifier CurrentUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new InvalidOperationException(
                "The current Windows account has no security identifier."
            );
    }

    private static DirectorySecurity PrivateDirectorySecurity()
    {
        DirectorySecurity s = new();
        MakePrivate(s, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        return s;
    }

    /// <summary>Full control for the current user, SYSTEM and Administrators only; no inherited entries.</summary>
    private static void MakePrivate(FileSystemSecurity s, InheritanceFlags inherit)
    {
        s.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (
            SecurityIdentifier sid in new[]
            {
                CurrentUserSid(),
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            }
        )
        {
            s.AddAccessRule(
                new FileSystemAccessRule(
                    sid,
                    FileSystemRights.FullControl,
                    inherit,
                    PropagationFlags.None,
                    AccessControlType.Allow
                )
            );
        }
        s.SetOwner(CurrentUserSid());
    }

    /// <summary>
    /// Windows may run background processes without a window, like openvmm, at a lower clock speed, and the guest with
    /// them. Best effort: a VM that is throttled still works.
    /// </summary>
    private static void DisablePowerThrottling(Process process)
    {
        const int ProcessPowerThrottling = 4;
        const uint ExecutionSpeed = 1; // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
        // Controlled by us (ControlMask) and off (StateMask), instead of Windows deciding.
        PowerThrottlingState state = new()
        {
            Version = 1,
            ControlMask = ExecutionSpeed,
            StateMask = 0,
        };
        _ = SetProcessInformation(
            process.SafeHandle,
            ProcessPowerThrottling,
            in state,
            Marshal.SizeOf<PowerThrottlingState>()
        );
    }

    /// <summary>\\?\C:\... is a long-path spelling of a drive path: returns it without the prefix.</summary>
    private static string StripLongPathPrefix(string path) =>
        path.Length >= 7
        && path.StartsWith(@"\\?\", StringComparison.Ordinal)
        && char.IsAsciiLetter(path[4])
        && path[5] == ':'
        && path[6] == '\\'
            ? path[4..]
            : path;

    /// <summary>The drive root of <paramref name="full"/>. Throws for network shares, network drives and devices.</summary>
    private static string GetLocalDriveRoot(string hostPath, string full)
    {
        // Drive paths have lost their \\?\ by now, so any other \\ path is a network share or a device.
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException(
                $"'{hostPath}' is a network or device path. Shares must be folders on a local drive."
            );
        string root = Path.GetPathRoot(full)
            ?? throw new ArgumentException($"'{hostPath}' has no drive.");
        if (new DriveInfo(root).DriveType is DriveType.Network)
            throw new ArgumentException(
                $"'{hostPath}' is on a network drive ({root}). Shares must be folders on a local drive."
            );
        return root;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GlobalMemoryStatusEx(MemoryStatus* status);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeHandle device,
        uint controlCode,
        nint input,
        int inputSize,
        nint output,
        int outputSize,
        out int returned,
        nint overlapped
    );

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessorFeaturePresent(uint feature);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        SafeHandle process,
        int informationClass,
        in PowerThrottlingState information,
        int size
    );

    /// <summary>MEMORYSTATUSEX; the fields after the first four aren't used.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public fixed ulong Rest[5];
    }

    /// <summary>PROCESS_POWER_THROTTLING_STATE</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }
}
