using System.Runtime.Versioning;

namespace MicroVM.Agent;

[SupportedOSPlatform("linux")]
internal static class Mounts
{
    /// <summary>The agent's own /proc, /sys and /dev.</summary>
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

    /// <summary>The image's proc, sys, dev, dev/pts, dev/shm and tmp. See SPEC section 8, boot order.</summary>
    public static void SetUpRootfs(string root)
    {
        if (!Directory.Exists(root))
            throw new InvalidOperationException(
                $"{root} does not exist: the image was not unpacked."
            );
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

    static void Mount(string source, string target, string fstype, uint flags, string? data)
    {
        EnsureDirectory(target);
        if (Native.mount(source, target, fstype, flags, data) != 0)
        {
            var errno = Native.Errno;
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
        var info = new DirectoryInfo(path);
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
