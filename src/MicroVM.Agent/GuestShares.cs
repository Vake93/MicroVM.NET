namespace MicroVM.Agent;

/// <summary>
/// Mounts virtio-fs shares inside the image's root (SPEC section 10) and unmounts them at shutdown. Mount points use
/// openat2(RESOLVE_IN_ROOT) so the image's symlinks resolve inside the image, not in the agent's file system.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class GuestShares
{
    static readonly Lock Gate = new();
    static readonly List<string> Mounted = []; // agent-side paths, in mount order

    public static void Mount(IReadOnlyList<Agent.Mount> mounts, string root)
    {
        // Parents first, so a share nested in another lands inside it.
        foreach (Mount m in mounts.OrderBy(m => m.GuestPath.Count(c => c == '/')))
        {
            string path = Validate(m);
            int fd = OpenOrCreateDirectory(root, path);
            try
            {
                string? failure = Native.MountVirtiofs(m.Tag, fd, m.ReadOnly);
                if (failure is not null)
                    throw Error($"Mounting share {m.Tag} at {path} failed: {failure}.");
                string mountPoint = new FileInfo($"/proc/self/fd/{fd}").LinkTarget
                    ?? throw Error($"Could not read where share {m.Tag} was mounted.");
                lock (Gate)
                    Mounted.Add(mountPoint);
            }
            finally
            {
                Native.close(fd);
            }
        }
    }

    /// <summary>Unmount in reverse order, so the host side gets every pending write. Never throws.</summary>
    public static void UnmountAll()
    {
        string[] mounted;
        lock (Gate)
        {
            mounted = [.. Mounted];
            Mounted.Clear();
        }
        for (int i = mounted.Length - 1; i >= 0; i--)
            if (Native.umount2(mounted[i], 0) != 0)
                Native.umount2(mounted[i], Native.MNT_DETACH); // still busy: detach, and let sync flush it
    }

    // Agent.Mount: the message, not this class's Mount method.
    static string Validate(Agent.Mount m)
    {
        if (m.Kind != MountKind.Virtiofs)
            throw Error($"Unsupported mount kind {m.Kind}.");
        if (m.Tag.Length == 0 || m.Tag.Length > 36 || !m.Tag.All(char.IsAsciiLetterOrDigit))
            throw Error($"Invalid share tag '{m.Tag}'.");
        string[] parts = m.GuestPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (
            !m.GuestPath.StartsWith('/')
            || parts.Length == 0
            || parts.Any(p => p is "." or "..")
            || m.GuestPath.Contains('\0', StringComparison.Ordinal)
        )
            throw Error($"Invalid guest path '{m.GuestPath}' for share {m.Tag}.");
        return "/" + string.Join('/', parts);
    }

    /// <summary>mkdir -p of <paramref name="path"/> inside <paramref name="root"/>. Returns an O_PATH fd.</summary>
    static int OpenOrCreateDirectory(string root, string path)
    {
        int rootFd = Native.open(root, DirectoryFlags);
        if (rootFd < 0)
            throw Error($"Could not open {root}: {Native.ErrnoText(Native.Errno)}.");
        int parent = rootFd;
        try
        {
            string prefix = "";
            foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                prefix += "/" + part;
                int fd = OpenInRoot(rootFd, prefix);
                if (fd < 0 && Native.Errno == Native.ENOENT)
                {
                    MakeDirectory(parent, part, prefix);
                    fd = OpenInRoot(rootFd, prefix);
                }
                if (fd < 0)
                    throw OpenFailure(Native.Errno, prefix, path);
                if (parent != rootFd)
                    Native.close(parent);
                parent = fd;
            }
            int result = parent;
            parent = rootFd; // handed to the caller
            return result;
        }
        finally
        {
            if (parent != rootFd)
                Native.close(parent);
            Native.close(rootFd);
        }
    }

    static int DirectoryFlags => Native.O_PATH | Native.O_DIRECTORY | Native.O_CLOEXEC;

    /// <summary>The directory's fd, or -1 with errno set.</summary>
    static int OpenInRoot(int rootFd, string path) =>
        Native.OpenAt2(
            rootFd,
            path,
            DirectoryFlags,
            Native.RESOLVE_IN_ROOT | Native.RESOLVE_NO_MAGICLINKS
        );

    /// <summary>One that already exists is fine.</summary>
    static void MakeDirectory(int parent, string name, string path)
    {
        if (
            Native.mkdirat(
                parent,
                name,
                0x1ED /* 0755 */
            ) != 0
            && Native.Errno != Native.EEXIST
        )
            throw Error(
                $"Could not create the mount point {path}: {Native.ErrnoText(Native.Errno)}."
            );
    }

    static AgentException OpenFailure(int errno, string prefix, string path) =>
        Error(
            errno is Native.ENOENT or Native.ENOTDIR
                ? $"{prefix} exists in the image but is not a directory (or is a broken symlink), so the share can't be mounted at {path}."
                : $"Could not open the mount point {prefix}: {Native.ErrnoText(errno)} (errno {errno})."
        );

    static AgentException Error(string message) => new(message);
}
