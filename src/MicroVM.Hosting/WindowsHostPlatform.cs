using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MicroVM.Hosting;

[SupportedOSPlatform("windows")]
internal sealed partial class WindowsHostPlatform : IHostPlatform
{
    /// <summary>Unix socket paths are limited to 108 bytes including the terminator.</summary>
    public const int MaxSocketPathBytes = 107;

    public HostCheck CheckHost() => WindowsHostChecks.Evaluate(GatherFacts());

    internal static WindowsHostFacts GatherFacts()
    {
        int build = Environment.OSVersion.Version.Build;
        bool x64 = RuntimeInformation.OSArchitecture == Architecture.X64;
        (bool dll, bool present, bool nested) = ProbeHypervisorPlatform();
        // Only meaningful when no hypervisor runs: with one running, Windows may report it as off.
        bool firmware =
            present
            || IsProcessorFeaturePresent(
                21 /* PF_VIRT_FIRMWARE_ENABLED */
            );
        return new WindowsHostFacts(build, x64, dll, present, firmware, nested);
    }

    /// <summary>Loads WinHvPlatform.dll, if it is there, and asks it what the hypervisor offers.</summary>
    static (bool DllPresent, bool Present, bool Nested) ProbeHypervisorPlatform()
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
    static unsafe (bool Present, bool Nested) QueryCapabilities(nint getCapabilityFn)
    {
        long value = 0;
        uint written = 0;
        delegate* unmanaged[Stdcall]<int, long*, uint, uint*, int> getCapability =
            (delegate* unmanaged[Stdcall]<int, long*, uint, uint*, int>)getCapabilityFn;
        int hr = getCapability(
            0 /* WHvCapabilityCodeHypervisorPresent */
            ,
            &value,
            sizeof(long),
            &written
        );
        bool present = hr >= 0 && value != 0;

        // WHV_PROCESSOR_FEATURES_BANKS: BanksCount, Reserved, Bank0, Bank1. NestedVirtSupport is bit 6 of Bank1.
        long* banks = stackalloc long[3];
        hr = getCapability(
            0x1006 /* WHvCapabilityCodeProcessorFeaturesBanks */
            ,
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

    public string CreatePrivateDirectory()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm",
            "r"
        );
        Directory.CreateDirectory(root);
        DirectorySecurity security = PrivateDirectorySecurity();
        for (int attempt = 0; attempt < 10; attempt++)
        {
            string dir = Path.Combine(root, Convert.ToHexStringLower(RandomBytes(4)));
            if (Directory.Exists(dir))
                continue;
            // The longest socket in it: the host's vsock port for the agent.
            string socket = Path.Combine(dir, "v.sock_1025");
            int longest = Encoding.UTF8.GetByteCount(socket);
            if (longest > MaxSocketPathBytes)
                throw new IOException(
                    $"The VM socket path '{socket}' is {longest} bytes, over the limit of {MaxSocketPathBytes}. The folder is under the Windows Local AppData known folder (the LOCALAPPDATA variable doesn't change it): use a user profile with a shorter path, or redirect that folder."
                );
            new DirectoryInfo(dir).Create(security);
            return dir;
        }
        throw new IOException($"Could not create a unique directory under '{root}'.");
    }

    static SecurityIdentifier CurrentUserSid()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User
            ?? throw new InvalidOperationException(
                "The current Windows account has no security identifier."
            );
    }

    /// <summary>Full control for the current user, SYSTEM and Administrators only; no inherited entries.</summary>
    static DirectorySecurity PrivateDirectorySecurity()
    {
        DirectorySecurity s = new();
        s.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit =
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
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
        return s;
    }

    static byte[] RandomBytes(int n) => RandomNumberGenerator.GetBytes(n);

    /// <summary>
    /// openvmm watches its stdin (--quit-on-stdin-eof, patch 0002): we hold the only write end, so it sees EOF however
    /// we end (Task Manager, a crash) and tears the VM down. Same as on Linux, so no job object.
    /// </summary>
    public Process StartContained(ProcessStartInfo startInfo)
    {
        if (!startInfo.RedirectStandardInput)
            throw new ArgumentException(
                "openvmm needs a redirected standard input: its end of file is what stops openvmm when this process ends.",
                nameof(startInfo)
            );
        // CreateNoWindow: Ctrl+C in the user's console must not reach the VMM before we can shut it down.
        startInfo.CreateNoWindow = true;
        startInfo.UseShellExecute = false;
        Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
        DisablePowerThrottling(process);
        return process;
    }

    /// <summary>
    /// Windows may run background processes without a window, like openvmm, at a lower clock speed, and the guest with
    /// them. Best effort: a VM that is throttled still works.
    /// </summary>
    static void DisablePowerThrottling(Process process)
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

    public string ResolveShareRoot(string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
            throw new ArgumentException("The host path is empty.");
        string full = StripLongPathPrefix(GetFullPath(hostPath));
        string root = GetLocalDriveRoot(hostPath, full);
        if (!Directory.Exists(full))
            throw new ArgumentException(
                File.Exists(full)
                    ? $"'{full}' is a file. Shares must be folders."
                    : $"The folder '{full}' does not exist."
            );
        return full.Length > root.Length ? Path.TrimEndingDirectorySeparator(full) : full;
    }

    static string GetFullPath(string hostPath)
    {
        try
        {
            return Path.GetFullPath(hostPath); // relative paths are relative to the current directory
        }
        catch (Exception e)
            when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"'{hostPath}' is not a valid path: {e.Message}", e);
        }
    }

    /// <summary>\\?\C:\... is a long-path spelling of a drive path: returns it without the prefix.</summary>
    static string StripLongPathPrefix(string path) =>
        path.Length >= 7
        && path.StartsWith(@"\\?\", StringComparison.Ordinal)
        && char.IsAsciiLetter(path[4])
        && path[5] == ':'
        && path[6] == '\\'
            ? path[4..]
            : path;

    /// <summary>The drive root of <paramref name="full"/>. Throws for network shares, network drives and devices.</summary>
    static string GetLocalDriveRoot(string hostPath, string full)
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

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessorFeaturePresent(uint feature);

    /// <summary>PROCESS_POWER_THROTTLING_STATE</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        SafeHandle process,
        int informationClass,
        in PowerThrottlingState information,
        int size
    );
}
