// Makes the exFAT volume that the non-NTFS share tests need (NonNtfsShareTests), and removes it again.
//
//   dotnet run tests/Tools/test-volume.cs -- create [--letter R]
//   dotnet run tests/Tools/test-volume.cs -- remove [--keep-disk]
//
// Run it as yourself: it asks for administrator rights (UAC on Windows, sudo on Linux) for the parts that need them.
// Either command can be run again. The volume is there until the next restart; `create` then attaches it again.
// `create` prints the line that points the tests to it, for the terminal they run in.
//
// Windows: an expandable 16 GB disk, attached as R:.
// Linux: a sparse 8 GB image, mounted at /mnt/microvm-exfat. Needs exfatprogs.
// macOS: a sparse 8 GB disk image, attached at /Volumes/MICROVM. Needs no administrator rights.

using System.ComponentModel;
using System.Diagnostics;

try
{
    switch (args)
    {
        case ["create"] when OperatingSystem.IsWindows():
            WindowsVolume.Create('R');
            return 0;
        case ["create", "--letter", [var letter]]
            when OperatingSystem.IsWindows() && char.ToUpperInvariant(letter) is >= 'D' and <= 'Z':
            WindowsVolume.Create(char.ToUpperInvariant(letter));
            return 0;
        case ["remove"] or ["remove", "--keep-disk"] when OperatingSystem.IsWindows():
            WindowsVolume.Remove(keepDisk: args.Length == 2);
            return 0;
        case [WindowsVolume.Elevated, "create", [var letter]]:
            WindowsVolume.Attach(letter);
            return 0;
        case [WindowsVolume.Elevated, "remove", var keepDisk]:
            WindowsVolume.Detach(bool.Parse(keepDisk));
            return 0;
        case ["create"] when OperatingSystem.IsLinux():
            LinuxVolume.Create();
            return 0;
        case ["remove"] or ["remove", "--keep-disk"] when OperatingSystem.IsLinux():
            LinuxVolume.Remove(keepDisk: args.Length == 2);
            return 0;
        case ["create"] when OperatingSystem.IsMacOS():
            MacVolume.Create();
            return 0;
        case ["remove"] or ["remove", "--keep-disk"] when OperatingSystem.IsMacOS():
            MacVolume.Remove(keepDisk: args.Length == 2);
            return 0;
        default:
            Console.Error.WriteLine(
                "usage: test-volume create [--letter D-Z (Windows)] | remove [--keep-disk]"
            );
            return 2;
    }
}
catch (Exception e)
    when (e
            is InvalidOperationException
                or IOException
                or UnauthorizedAccessException
                or Win32Exception
    )
{
    Console.Error.WriteLine($"error: {e.Message}");
    if (args is [WindowsVolume.Elevated, ..])
    {
        Console.Error.WriteLine("Press Enter to close this window.");
        Console.ReadLine();
    }
    return 1;
}

internal static class WindowsVolume
{
    /// <summary>First argument of the copy of this program that runs as administrator, in a window of its own.</summary>
    public const string Elevated = "--elevated";

    private const string Label = "MICROVM";
    private const int SizeMb = 16 * 1024;

    // Only administrators can write here, so nobody else can change what diskpart runs.
    private static readonly string s_folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "MicroVM test volume"
    );
    private static readonly string s_disk = Path.Combine(s_folder, "exfat.vhdx");
    private static readonly string s_diskPart = Path.Combine(
        Environment.SystemDirectory,
        "diskpart.exe"
    );

    public static void Create(char letter)
    {
        DriveInfo drive = new(letter.ToString());
        if (drive.DriveType != DriveType.NoRootDirectory && !IsOurs(drive))
            throw new InvalidOperationException(
                $"Drive {letter}: is used by another volume. Pick a free letter with --letter."
            );
        if (!IsOurs(drive))
        {
            if (Environment.IsPrivilegedProcess)
                Attach(letter);
            else
                RunElevated("create", letter.ToString());
        }
        string tests = Directory.CreateDirectory($@"{letter}:\t").FullName;
        Console.WriteLine($"{letter}: is ready. For the share tests:");
        Console.WriteLine($"$env:MICROVM_TEST_NONNTFS_DIR=\"{tests}\"");
    }

    public static void Remove(bool keepDisk)
    {
        if (Environment.IsPrivilegedProcess)
            Detach(keepDisk);
        else
            RunElevated("remove", keepDisk.ToString());
        Console.WriteLine(
            keepDisk
                ? $"Detached the test volume. Its disk is {s_disk}."
                : "Removed the test volume."
        );
    }

    /// <summary>Shows the UAC prompt. An error stays readable in the new window until the user closes it.</summary>
    private static void RunElevated(params string[] arguments)
    {
        string self = Environment.ProcessPath
            ?? throw new InvalidOperationException("Can't tell which program this is.");
        Console.WriteLine("Asking for administrator rights...");
        ProcessStartInfo info = new(self, [Elevated, .. arguments])
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException("The administrator window did not open.");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Failed; the administrator window said why.");
    }

    /// <summary>Attaches the disk, making it first if there is none. As administrator.</summary>
    public static void Attach(char letter)
    {
        Directory.CreateDirectory(s_folder);
        if (!File.Exists(s_disk))
            CreateDisk(letter);
        else
            // It may be attached (under another letter) or get its old letter back at once. Neither is an error:
            // the check below decides.
            DiskPart(
                $"select vdisk file=\"{s_disk}\"",
                "attach vdisk noerr",
                "select partition 1",
                $"assign letter={letter} noerr"
            );
        if (!IsOurs(new DriveInfo(letter.ToString())))
            throw new InvalidOperationException(
                $"{s_disk} did not come up as {letter}: with exFAT."
            );
    }

    /// <summary>Detaches the disk and, unless it's kept, deletes it. As administrator.</summary>
    public static void Detach(bool keepDisk)
    {
        if (File.Exists(s_disk))
            DetachDisk();
        if (!keepDisk && Directory.Exists(s_folder))
            Directory.Delete(s_folder, recursive: true);
    }

    private static void CreateDisk(char letter)
    {
        try
        {
            DiskPart(
                $"create vdisk file=\"{s_disk}\" maximum={SizeMb} type=expandable",
                $"select vdisk file=\"{s_disk}\"",
                "attach vdisk",
                "create partition primary",
                $"format fs=exfat label={Label} quick",
                $"assign letter={letter}"
            );
        }
        catch
        {
            // Or the next run would take the half-made disk for a finished one.
            if (File.Exists(s_disk))
            {
                DetachDisk();
                File.Delete(s_disk);
            }
            throw;
        }
    }

    private static void DetachDisk() =>
        DiskPart($"select vdisk file=\"{s_disk}\"", "detach vdisk noerr");

    private static void DiskPart(params string[] script)
    {
        string file = Path.Combine(s_folder, $"{Guid.NewGuid()}.txt");
        try
        {
            File.WriteAllLines(file, script);
            Shell.Run(s_diskPart, "/s", file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static bool IsOurs(DriveInfo drive) =>
        drive.IsReady && drive.DriveFormat == "exFAT" && drive.VolumeLabel == Label;
}

internal static class LinuxVolume
{
    private const string MountPoint = "/mnt/microvm-exfat";
    private const long Size = 8L * 1024 * 1024 * 1024;

    private static readonly string s_artifacts = Shell.Artifacts;
    private static readonly string s_image = Path.Combine(s_artifacts, "test-volume", "exfat.img");

    private static bool IsMounted =>
        File.ReadLines("/proc/self/mounts").Any(line => line.Split(' ')[1] == MountPoint);

    public static void Create()
    {
        // The user behind sudo, in case someone uses it anyway.
        string user = Environment.GetEnvironmentVariable("SUDO_UID") ?? Shell.Read("id", "-u");
        string group = Environment.GetEnvironmentVariable("SUDO_GID") ?? Shell.Read("id", "-g");
        if (!IsMounted)
        {
            if (!File.Exists(s_image))
                CreateImage($"{user}:{group}");
            AsRoot("mkdir", "-p", MountPoint);
            AsRoot("mount", "-o", $"loop,uid={user},gid={group}", s_image, MountPoint);
        }
        string tests = Directory.CreateDirectory(MountPoint + "/t").FullName;
        Console.WriteLine($"{MountPoint} is ready. For the share tests:");
        Console.WriteLine($"export MICROVM_TEST_NONNTFS_DIR={tests}");
    }

    public static void Remove(bool keepDisk)
    {
        if (IsMounted)
            AsRoot("umount", MountPoint);
        if (Directory.Exists(MountPoint))
            AsRoot("rmdir", MountPoint);
        if (!keepDisk && File.Exists(s_image))
            File.Delete(s_image);
        Console.WriteLine(
            keepDisk
                ? $"Unmounted the test volume. Its image is {s_image}."
                : "Removed the test volume."
        );
    }

    private static void CreateImage(string owner)
    {
        // Debian leaves the sbin folders out of a user's PATH.
        string mkfs = new[]
        {
            "/usr/sbin/mkfs.exfat",
            "/sbin/mkfs.exfat",
            "/usr/bin/mkfs.exfat",
        }.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("mkfs.exfat not found: install exfatprogs.");
        string folder = Directory
            .CreateDirectory(Path.Combine(s_artifacts, "test-volume"))
            .FullName;
        string unfinished = s_image + ".new";
        using (FileStream file = File.Create(unfinished))
            file.SetLength(Size); // sparse
        Shell.Run(mkfs, "-L", "MICROVM", unfinished);
        File.Move(unfinished, s_image);
        // As root, or later builds can't write to artifacts/.
        if (Environment.IsPrivilegedProcess)
            Shell.Run("chown", owner, s_artifacts, folder, s_image);
    }

    private static void AsRoot(string command, params string[] arguments)
    {
        if (Environment.IsPrivilegedProcess)
            Shell.Run(command, arguments);
        else
            Shell.Run("sudo", [command, .. arguments]);
    }
}

internal static class MacVolume
{
    private const string MountPoint = "/Volumes/MICROVM";

    private static readonly string s_image = Path.Combine(
        Shell.Artifacts,
        "test-volume",
        "exfat.sparseimage"
    );

    private static bool IsMounted =>
        DriveInfo
            .GetDrives()
            .Any(d =>
                d.Name == MountPoint
                && d.IsReady
                && d.DriveFormat.Equals("exfat", StringComparison.OrdinalIgnoreCase)
            );

    public static void Create()
    {
        if (!IsMounted)
        {
            if (!File.Exists(s_image))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(s_image) ?? Shell.Artifacts);
                // A sparse image grows as it is written.
                Shell.Run(
                    "/usr/bin/hdiutil",
                    "create",
                    "-size",
                    "8g",
                    "-type",
                    "SPARSE",
                    "-fs",
                    "ExFAT",
                    "-volname",
                    "MICROVM",
                    s_image
                );
            }
            Shell.Run("/usr/bin/hdiutil", "attach", s_image);
            if (!IsMounted)
                throw new InvalidOperationException(
                    $"{s_image} did not come up at {MountPoint} with exFAT."
                );
        }
        string tests = Directory.CreateDirectory(MountPoint + "/t").FullName;
        Console.WriteLine($"{MountPoint} is ready. For the share tests:");
        Console.WriteLine($"export MICROVM_TEST_NONNTFS_DIR={tests}");
    }

    public static void Remove(bool keepDisk)
    {
        if (IsMounted)
            Shell.Run("/usr/sbin/diskutil", "eject", MountPoint);
        if (!keepDisk && File.Exists(s_image))
            File.Delete(s_image);
        Console.WriteLine(
            keepDisk
                ? $"Detached the test volume. Its image is {s_image}."
                : "Removed the test volume."
        );
    }
}

internal static class Shell
{
    public static readonly string Artifacts = Path.GetFullPath(
        Path.Combine(
            AppContext.GetData("EntryPointFileDirectoryPath") as string
                ?? throw new InvalidOperationException("Run this with dotnet run."),
            "../../artifacts"
        )
    );

    /// <summary>Runs a command in this terminal, so sudo can ask for a password. It must succeed.</summary>
    public static void Run(string file, params string[] arguments)
    {
        using Process process = Process.Start(file, arguments);
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{Path.GetFileName(file)} {string.Join(' ', arguments)} failed (exit code {process.ExitCode})."
            );
    }

    /// <summary>What a command prints. It must succeed.</summary>
    public static string Read(string file, params string[] arguments)
    {
        ProcessStartInfo info = new(file, arguments) { RedirectStandardOutput = true };
        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException($"{file} did not start.");
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0
            ? output.Trim()
            : throw new InvalidOperationException($"{file} failed (exit code {process.ExitCode}).");
    }
}
