using System.Diagnostics;

namespace MicroVM.Agent;

[SupportedOSPlatform("linux")]
internal static class Mounts
{
    public static void SetUpAgent() => MountKernelFileSystems("");

    /// <summary>The serial of the image disk. Matches VmSpec.RootDiskSerial on the host.</summary>
    public const string RootDiskSerial = "microvm-rootfs";

    /// <summary>The serial of the disk for what the guest writes. Matches VmSpec.TempDiskSerial on the host.</summary>
    public const string TempDiskSerial = "microvm-temp";

    private const string Lower = "/lower";
    private const string Rw = "/rw";
    private const string RwTmp = Rw + "/tmp";
    private static string? s_tempDevice;

    /// <summary>
    /// The image at <paramref name="root"/>, then its proc, sys, dev, dev/pts, dev/shm and tmp (SPEC section 8). The
    /// image is already there (initramfs) or on a read-only EROFS disk under an overlay (SPEC D8), whose writable
    /// layer is a tmpfs or, with <paramref name="tempDisk"/>, the temporary disk. That disk then holds /tmp too.
    /// </summary>
    public static void SetUpRootfs(string root, bool tempDisk)
    {
        if (!Directory.Exists(root))
            throw new InvalidOperationException(
                $"{root} does not exist: the initramfs is not ours."
            );
        bool fromDisk = !Directory.EnumerateFileSystemEntries(root).Any();
        if (tempDisk && !fromDisk)
            throw new InvalidOperationException("A temporary disk needs the image on a disk too.");
        bool newLayer = fromDisk && MountImageDisk(root, tempDisk);
        MountSpecial(root, tempDisk);
        if (newLayer)
            CopyRootAttributes(Lower, root);
    }

    /// <summary>Returns false when the writable layer has files from an earlier VM.</summary>
    private static bool MountImageDisk(string root, bool tempDisk)
    {
        Mount(FindDisk(RootDiskSerial), Lower, "erofs", Native.MS_RDONLY, null);
        // No nosuid or nodev: they would apply to files copied up from the image.
        if (tempDisk)
        {
            // No flushes to the host's drive: they only help when the host goes down, and the disk is lost then anyway.
            string device = FindDisk(TempDiskSerial);
            Mount(device, Rw, "ext4", 0, "nobarrier");
            s_tempDevice = device;
        }
        else
            Mount("tmpfs", Rw, "tmpfs", 0, "mode=0755");
        bool newLayer = !Directory.Exists(Rw + "/upper");
        EnsureDirectory(Rw + "/upper");
        EnsureDirectory(Rw + "/work");
        Mount(
            "overlay",
            root,
            "overlay",
            0,
            $"lowerdir={Lower},upperdir={Rw}/upper,workdir={Rw}/work"
        );
        return newLayer;
    }

    /// <summary>
    /// Unmounts the temporary disk, if there is one, so the next VM finds a clean file system. Call it once every
    /// process has been killed. Never throws.
    /// </summary>
    public static void UnmountTempDisk()
    {
        if (Interlocked.Exchange(ref s_tempDevice, null) is not { } device)
            return;
        Native.sync(); // takes as long as it takes, so that little is left to write below
        Native.umount2(Launcher.Root, Native.MNT_DETACH); // with everything mounted below it
        Native.umount2(Rw, Native.MNT_DETACH);
        // The file system lives on until the last killed process has let go of its files. Until then, the kernel
        // refuses to open the disk exclusively.
        Stopwatch elapsed = Stopwatch.StartNew();
        int fd;
        while ((fd = Native.open(device, Native.O_EXCL | Native.O_CLOEXEC)) < 0)
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(10))
            {
                Native.WriteConsole(
                    $"microvm-init: the temporary disk is still in use: {Native.ErrnoText(Native.Errno)}\n"
                );
                return;
            }
            // A command that was being started when everything was killed.
            Native.kill(-1, Native.SIGKILL);
            Thread.Sleep(5);
        }
        Native.close(fd);
    }

    /// <summary>
    /// The virtio-blk disk with this serial. The driver is built in and probes before /init runs, but give it a
    /// moment in case a slow host delays it.
    /// </summary>
    private static string FindDisk(string serial)
    {
        TimeSpan wait = TimeSpan.FromSeconds(5);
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
                    serial == RootDiskSerial
                        ? $"No image disk: neither the initramfs nor a virtio-blk disk with serial '{serial}' holds the image."
                        : $"No virtio-blk disk with serial '{serial}'."
                );
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// A merged overlay directory shows the upper directory's owner, mode and times. The upper root is ours, so
    /// give it the image root's.
    /// </summary>
    private static void CopyRootAttributes(string from, string to)
    {
        (uint uid, uint gid) = Native.Owner(from);
        if (Native.chown(to, uid, gid) != 0)
            throw new InvalidOperationException(
                $"chown {to} failed: {Native.ErrnoText(Native.Errno)}"
            );
        File.SetUnixFileMode(to, File.GetUnixFileMode(from)); // after chown, which clears setuid and setgid
        Directory.SetLastWriteTimeUtc(to, Directory.GetLastWriteTimeUtc(from));
    }

    /// <summary>proc, sys and dev under <paramref name="root"/>: the agent's own ("") or the image's.</summary>
    private static void MountKernelFileSystems(string root)
    {
        const uint Flags = Native.MS_NOSUID | Native.MS_NODEV | Native.MS_NOEXEC;
        Mount("proc", root + "/proc", "proc", Flags, null);
        Mount("sysfs", root + "/sys", "sysfs", Flags, null);
        Mount("devtmpfs", root + "/dev", "devtmpfs", Native.MS_NOSUID, "mode=0755");
    }

    private static void MountSpecial(string root, bool tempDisk)
    {
        MountKernelFileSystems(root);
        LinkStandardStreams(root + "/dev");
        Mount(
            "devpts",
            root + "/dev/pts",
            "devpts",
            Native.MS_NOSUID | Native.MS_NOEXEC,
            "newinstance,ptmxmode=0666,mode=0620,gid=5"
        );
        Mount("tmpfs", root + "/dev/shm", "tmpfs", Native.MS_NOSUID | Native.MS_NODEV, "mode=1777");
        if (tempDisk)
            MountTmpFromTempDisk(root + "/tmp");
        else
            Mount("tmpfs", root + "/tmp", "tmpfs", Native.MS_NOSUID | Native.MS_NODEV, "mode=1777");
    }

    /// <summary>A folder of its own on the disk, so /tmp hides the image's files as the tmpfs does.</summary>
    private static void MountTmpFromTempDisk(string target)
    {
        EnsureDirectory(RwTmp);
        File.SetUnixFileMode(RwTmp, (UnixFileMode)0x3FF); // 1777, also if an earlier VM stopped before this
        Mount(RwTmp, target, "", Native.MS_BIND, null);
        // A bind mount takes flags only when it is remounted.
        const uint Flags = Native.MS_REMOUNT | Native.MS_BIND | Native.MS_NOSUID | Native.MS_NODEV;
        Mount(RwTmp, target, "", Flags, null);
    }

    /// <summary>
    /// The links Docker makes and devtmpfs doesn't. Images log through /dev/stdout and /dev/stderr, and bash's
    /// &lt;(...) needs /dev/fd.
    /// </summary>
    private static void LinkStandardStreams(string dev)
    {
        File.CreateSymbolicLink(dev + "/fd", "/proc/self/fd");
        File.CreateSymbolicLink(dev + "/stdin", "/proc/self/fd/0");
        File.CreateSymbolicLink(dev + "/stdout", "/proc/self/fd/1");
        File.CreateSymbolicLink(dev + "/stderr", "/proc/self/fd/2");
    }

    private static void Mount(string source, string target, string fstype, uint flags, string? data)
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
    private static void EnsureDirectory(string path)
    {
        DirectoryInfo info = new(path);
        if (info.Exists && info.LinkTarget is null)
            return;
        if (info.LinkTarget is not null || File.Exists(path))
            throw new InvalidOperationException(
                $"{path} exists but is not a directory, so it can't be a mount point."
            );
        if (Native.mkdir(path, Native.Mode755) != 0 && Native.Errno != Native.EEXIST)
            throw new InvalidOperationException(
                $"mkdir {path} failed: {Native.ErrnoText(Native.Errno)}"
            );
    }
}
