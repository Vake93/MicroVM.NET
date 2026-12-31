using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;

namespace MicroVM.Hosting;

/// <summary>What the Linux and macOS host platforms do the same way.</summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
internal static class UnixHost
{
    public const UnixFileMode OwnerOnly =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// openvmm watches its stdin (--quit-on-stdin-eof, patch 0002): we hold the only write end, so it sees EOF however
    /// we end and tears the VM down. The patch also puts openvmm in its own process group, so a terminal's Ctrl+C
    /// reaches only us.
    /// </summary>
    public static Process StartContained(ProcessStartInfo startInfo)
    {
        HostPlatformCommon.RequireRedirectedStdin(startInfo);
        HostPlatformCommon.LimitEnvironment(startInfo);
        startInfo.UseShellExecute = false;
        EnsureExecutable(startInfo.FileName);
        return Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
    }

    public static void CreateUserDirectory(string path)
    {
        Directory.CreateDirectory(path, OwnerOnly);
        if ((File.GetUnixFileMode(path) & ~OwnerOnly) == 0)
            return;
        try
        {
            File.SetUnixFileMode(path, OwnerOnly); // made by an older version, or by another program
        }
        catch (UnauthorizedAccessException) { } // someone else's folder, shared on purpose
    }

    public static void CreateClosedDirectory(string path) =>
        Directory.CreateDirectory(path, OwnerOnly);

    public static string? DescribePortError(SocketError error) =>
        error switch
        {
            SocketError.AccessDenied =>
                "isn't allowed for this user (ports below 1024 usually need root)",
            SocketError.AddressAlreadyInUse => "is already in use",
            _ => null,
        };

    /// <summary>A private directory under the user's local data folder, mode 0700 from the start.</summary>
    public static string CreatePrivateDirectory(string tooLongHint)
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
            tooLongHint
        );
    }

    /// <summary>A new file for the owner only, which loses its name at once, so nothing is left to delete.</summary>
    public static FileStream CreateUnnamedFile(string directory, long size)
    {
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
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static string ResolveShareRoot(string hostPath)
    {
        string full = HostPlatformCommon.GetFullPath(hostPath);
        HostPlatformCommon.RequireDirectory(full);
        return full.Length > 1 ? Path.TrimEndingDirectorySeparator(full) : full;
    }

    /// <summary>
    /// Only <c>ro</c>. <c>metadata</c> stores Linux modes in NTFS extended attributes on Windows; on a Unix host the
    /// file system has real modes and owners.
    /// </summary>
    public static string GetShareMountOptions(bool readOnly) => readOnly ? "ro" : "";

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
}
