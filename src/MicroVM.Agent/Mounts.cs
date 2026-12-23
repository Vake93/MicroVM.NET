using System.Diagnostics;

namespace MicroVM.Agent;

[SupportedOSPlatform("linux")]
internal static class Mounts
{
    public static void SetUpAgent()
    {
        Mount("proc", "/proc", "proc", Native.MS_NOSUID | Native.MS_NODEV | Native.MS_NOEXEC, null);
        Mount(
            "sysfs",
            "/sys",
            "sysfs",
            Native.MS_NOSUID | Native.MS_NODEV | Native.MS_NOEXEC,
            null
        );
        Mount("devtmpfs", "/dev", "devtmpfs", Native.MS_NOSUID, "mode=0755");
    }

    /// <summary>The serial of the image disk. Matches VmSpec.RootDiskSerial on the host.</summary>
    public const string RootDiskSerial = "microvm-rootfs";

    const string Lower = "/lower";
    const string Rw = "/rw";

    /// <summary>
    /// The image at <paramref name="root"/>, then its proc, sys, dev, dev/pts, dev/shm and tmp (SPEC section 8). The
    /// image is already there (initramfs) or on a read-only EROFS disk under a tmpfs overlay (SPEC D8).
    /// </summary>
    public static void SetUpRootfs(string root)
    {
        if (!Directory.Exists(root))
            throw new InvalidOperationException(
                $"{root} does not exist: the initramfs is not ours."
            );
        bool fromDisk = !Directory.EnumerateFileSystemEntries(root).Any();
        if (fromDisk)
            MountImageDisk(root);
        MountSpecial(root);
        if (fromDisk)
            CopyRootAttributes(Lower, root);
    }

    static void MountImageDisk(string root)
    {
        string device = FindDisk(RootDiskSerial, TimeSpan.FromSeconds(5));
        Mount(device, Lower, "erofs", Native.MS_RDONLY, null);
        // No nosuid or nodev: they would apply to files copied up from the image.
        Mount("tmpfs", Rw, "tmpfs", 0, "mode=0755");
        EnsureDirectory(Rw + "/upper");
        EnsureDirectory(Rw + "/work");
        Mount(
            "overlay",
            root,
            "overlay",
            0,
            $"lowerdir={Lower},upperdir={Rw}/upper,workdir={Rw}/work"
        );
    }

    /// <summary>
    /// The virtio-blk disk with this serial. The driver is built in and probes before /init runs, but give it a
    /// moment in case a slow host delays it.
    /// </summary>
    static string FindDisk(string serial, TimeSpan wait)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (Directory.Exists("/sys/block"))
                foreach (string dir in Directory.EnumerateDirectories("/sys/block", "vd*"))
                {
                    string serialFile = Path.Combine(dir, "serial");
                    if (
                        File.Exists(serialFile)
                        && File.ReadAllText(serialFile).Trim('\0', ' ', '\n') == serial
                    )
                        return "/dev/" + Path.GetFileName(dir);
                }
            if (elapsed.Elapsed > wait)
                throw new InvalidOperationException(
                    $"No image disk: neither the initramfs nor a virtio-blk disk with serial '{serial}' holds the image."
                );
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// A merged overlay directory shows the upper directory's owner, mode and times. The upper root is ours, so
    /// give it the image root's.
    /// </summary>
    static void CopyRootAttributes(string from, string to)
    {
        (uint uid, uint gid) = Native.Owner(from);
        if (Native.chown(to, uid, gid) != 0)
            throw new InvalidOperationException(
                $"chown {to} failed: {Native.ErrnoText(Native.Errno)}"
            );
        File.SetUnixFileMode(to, File.GetUnixFileMode(from)); // after chown, which clears setuid and setgid
        Directory.SetLastWriteTimeUtc(to, Directory.GetLastWriteTimeUtc(from));
    }

    static void MountSpecial(string root)
    {
        Mount(
            "proc",
            root + "/proc",
            "proc",
            Native.MS_NOSUID | Native.MS_NODEV | Native.MS_NOEXEC,
            null
        );
        Mount(
            "sysfs",
            root + "/sys",
            "sysfs",
            Native.MS_NOSUID | Native.MS_NODEV | Native.MS_NOEXEC,
            null
        );
        Mount("devtmpfs", root + "/dev", "devtmpfs", Native.MS_NOSUID, "mode=0755");
        LinkStandardStreams(root + "/dev");
        Mount(
            "devpts",
            root + "/dev/pts",
            "devpts",
            Native.MS_NOSUID | Native.MS_NOEXEC,
            "newinstance,ptmxmode=0666,mode=0620,gid=5"
        );
        Mount("tmpfs", root + "/dev/shm", "tmpfs", Native.MS_NOSUID | Native.MS_NODEV, "mode=1777");
        Mount("tmpfs", root + "/tmp", "tmpfs", Native.MS_NOSUID | Native.MS_NODEV, "mode=1777");
    }

    /// <summary>
    /// The links Docker makes and devtmpfs doesn't. Images log through /dev/stdout and /dev/stderr, and bash's
    /// &lt;(...) needs /dev/fd.
    /// </summary>
    static void LinkStandardStreams(string dev)
    {
        File.CreateSymbolicLink(dev + "/fd", "/proc/self/fd");
        File.CreateSymbolicLink(dev + "/stdin", "/proc/self/fd/0");
        File.CreateSymbolicLink(dev + "/stdout", "/proc/self/fd/1");
        File.CreateSymbolicLink(dev + "/stderr", "/proc/self/fd/2");
    }

    static void Mount(string source, string target, string fstype, uint flags, string? data)
    {
        EnsureDirectory(target);
        if (Native.mount(source, target, fstype, flags, data) != 0)
        {
            int errno = Native.Errno;
            if (errno == Native.EBUSY)
                return; // already mounted (the kernel may mount devtmpfs itself)
            throw new InvalidOperationException(
                $"mount {fstype} on {target} failed: {Native.ErrnoText(errno)} (errno {errno})"
            );
        }
    }

    /// <summary>Create a mount point. If an image has a symlink or file there, that is an error, not something to follow.</summary>
    static void EnsureDirectory(string path)
    {
        DirectoryInfo info = new(path);
        if (info.Exists && info.LinkTarget is null)
            return;
        if (info.LinkTarget is not null || File.Exists(path))
            throw new InvalidOperationException(
                $"{path} exists but is not a directory, so it can't be a mount point."
            );
        if (Native.mkdir(path, 0x1ED) != 0 && Native.Errno != Native.EEXIST)
            throw new InvalidOperationException(
                $"mkdir {path} failed: {Native.ErrnoText(Native.Errno)}"
            );
    }
}
