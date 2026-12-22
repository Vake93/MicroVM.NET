using System.ComponentModel;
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
        bool dll = NativeLibrary.TryLoad(
            "WinHvPlatform.dll",
            typeof(WindowsHostPlatform).Assembly,
            DllImportSearchPath.System32,
            out nint handle
        );
        bool present = false;
        if (dll)
        {
            try
            {
                if (NativeLibrary.TryGetExport(handle, "WHvGetCapability", out nint fn))
                {
                    unsafe
                    {
                        long value = 0;
                        uint written = 0;
                        delegate* unmanaged[Stdcall]<int, long*, uint, uint*, int> getCapability =
                            (delegate* unmanaged[Stdcall]<int, long*, uint, uint*, int>)fn;
                        int hr = getCapability(
                            0 /* WHvCapabilityCodeHypervisorPresent */
                            ,
                            &value,
                            sizeof(long),
                            &written
                        );
                        present = hr >= 0 && value != 0;
                    }
                }
            }
            finally
            {
                NativeLibrary.Free(handle);
            }
        }
        // Only meaningful when no hypervisor runs: with one running, Windows may report it as off.
        bool firmware =
            present
            || IsProcessorFeaturePresent(
                21 /* PF_VIRT_FIRMWARE_ENABLED */
            );
        return new WindowsHostFacts(build, x64, dll, present, firmware);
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
            // The longest socket we create is "<dir>\m.sock".
            int longest = Encoding.UTF8.GetByteCount(Path.Combine(dir, "m.sock"));
            if (longest > MaxSocketPathBytes)
                throw new IOException(
                    $"The VM socket path '{Path.Combine(dir, "m.sock")}' is {longest} bytes, over the limit of {MaxSocketPathBytes}. The folder is under the Windows Local AppData known folder (the LOCALAPPDATA variable doesn't change it): use a user profile with a shorter path, or redirect that folder."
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

    public Process StartContained(ProcessStartInfo startInfo)
    {
        // CreateNoWindow: Ctrl+C in the user's console must not reach the VMM before we can shut it down.
        startInfo.CreateNoWindow = true;
        startInfo.UseShellExecute = false;
        nint job = KillOnCloseJob.Instance;
        Process p = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
        if (!AssignProcessToJobObject(job, p.Handle))
        {
            int error = Marshal.GetLastPInvokeError();
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            p.Dispose();
            throw new Win32Exception(
                error,
                $"Could not add {Path.GetFileName(startInfo.FileName)} to a job object."
            );
        }
        return p;
    }

    public string ResolveShareRoot(string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
            throw new ArgumentException("The host path is empty.");
        string full;
        try
        {
            full = Path.GetFullPath(hostPath); // relative paths are relative to the current directory
        }
        catch (Exception e)
            when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"'{hostPath}' is not a valid path: {e.Message}", e);
        }

        // \\?\C:\... is a long-path spelling of a drive path. Other \\ paths are network shares or devices.
        if (
            full.Length >= 7
            && full.StartsWith(@"\\?\", StringComparison.Ordinal)
            && char.IsAsciiLetter(full[4])
            && full[5] == ':'
            && full[6] == '\\'
        )
            full = full[4..];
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
        if (!Directory.Exists(full))
            throw new ArgumentException(
                File.Exists(full)
                    ? $"'{full}' is a file. Shares must be folders."
                    : $"The folder '{full}' does not exist."
            );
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

    /// <summary>
    /// One job object per process with KILL_ON_JOB_CLOSE. Its handle is never closed explicitly: when this process
    /// ends, however it ends, Windows closes the handle and kills every process in the job.
    /// </summary>
    static class KillOnCloseJob
    {
        public static readonly IntPtr Instance = Create();

        static unsafe IntPtr Create()
        {
            nint job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObject failed.");
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (
                !SetInformationJobObject(
                    job,
                    9 /* JobObjectExtendedLimitInformation */
                    ,
                    &info,
                    (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)
                )
            )
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    "SetInformationJobObject failed."
                );
            return job;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount,
            WriteOperationCount,
            OtherOperationCount,
            ReadTransferCount,
            WriteTransferCount,
            OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport(
        "kernel32.dll",
        SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16
    )]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(
        IntPtr job,
        int infoClass,
        void* info,
        uint length
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessorFeaturePresent(uint feature);
}
