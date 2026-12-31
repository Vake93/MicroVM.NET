namespace MicroVM.Agent;

/// <summary>Mounting a virtio-fs share with the mount API.</summary>
internal static unsafe partial class Native
{
    // The mount API: the same numbers on x86_64 and arm64.
    private const long SYS_move_mount = 429,
        SYS_fsopen = 430,
        SYS_fsconfig = 431,
        SYS_fsmount = 432;

    private const uint FSOPEN_CLOEXEC = 1,
        FSMOUNT_CLOEXEC = 1,
        FSCONFIG_SET_FLAG = 0,
        FSCONFIG_SET_STRING = 1,
        FSCONFIG_CMD_CREATE = 6,
        MOUNT_ATTR_RDONLY = 1,
        MOVE_MOUNT_F_EMPTY_PATH = 4,
        MOVE_MOUNT_T_EMPTY_PATH = 0x40;

    /// <summary>
    /// Mounts virtio-fs share <paramref name="tag"/> on the directory <paramref name="targetFd"/> refers to, with the
    /// mount API (fsopen, fsmount, move_mount), so no path is resolved again. Returns null, or why it failed.
    /// </summary>
    public static string? MountVirtiofs(string tag, int targetFd, bool readOnly)
    {
        int fs;
        fixed (byte* type = CString("virtiofs"))
            fs = (int)syscall(SYS_fsopen, (long)type, FSOPEN_CLOEXEC, 0, 0);
        if (fs < 0)
            return MountFailure("fsopen");
        try
        {
            return CreateFileSystem(fs, tag, readOnly) ?? AttachMount(fs, targetFd, readOnly);
        }
        finally
        {
            close(fs);
        }
    }

    /// <summary>Configures the fsopen context <paramref name="fs"/> and creates its file system. null on success.</summary>
    private static string? CreateFileSystem(int fs, string tag, bool readOnly)
    {
        fixed (
            byte* source = CString("source"),
                name = CString(tag),
                ro = CString("ro")
        )
        {
            if (syscall5(SYS_fsconfig, fs, FSCONFIG_SET_STRING, (long)source, (long)name, 0) != 0)
                return MountFailure("fsconfig source");
            if (readOnly && syscall5(SYS_fsconfig, fs, FSCONFIG_SET_FLAG, (long)ro, 0, 0) != 0)
                return MountFailure("fsconfig ro");
            if (syscall5(SYS_fsconfig, fs, FSCONFIG_CMD_CREATE, 0, 0, 0) != 0)
                return MountFailure("fsconfig create");
            return null;
        }
    }

    /// <summary>Makes a mount of the created file system and moves it onto the target. null on success.</summary>
    private static string? AttachMount(int fs, int targetFd, bool readOnly)
    {
        int mnt = (int)syscall(
            SYS_fsmount,
            fs,
            FSMOUNT_CLOEXEC,
            readOnly ? MOUNT_ATTR_RDONLY : 0,
            0
        );
        if (mnt < 0)
            return MountFailure("fsmount");
        try
        {
            const uint moveFlags = MOVE_MOUNT_F_EMPTY_PATH | MOVE_MOUNT_T_EMPTY_PATH;
            fixed (byte* empty = CString(""))
            {
                if (
                    syscall5(SYS_move_mount, mnt, (long)empty, targetFd, (long)empty, moveFlags)
                    != 0
                )
                    return MountFailure("move_mount");
            }
            return null;
        }
        finally
        {
            close(mnt);
        }
    }

    /// <summary>Call right after the failed syscall, before anything overwrites errno.</summary>
    private static string MountFailure(string step)
    {
        int errno = Errno;
        return $"{step}: {ErrnoText(errno)} (errno {errno})";
    }
}
