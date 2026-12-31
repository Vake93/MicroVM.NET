namespace MicroVM.Agent;

/// <summary>
/// Opens folders of the image with openat2(RESOLVE_IN_ROOT), so the image's symlinks resolve inside the image, not in
/// the agent's file system.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class ImageFolder
{
    private static int DirectoryFlags => Native.O_PATH | Native.O_DIRECTORY | Native.O_CLOEXEC;

    /// <summary>
    /// mkdir -p of <paramref name="path"/> inside <paramref name="root"/>. Returns an O_PATH fd, or throws an
    /// <see cref="AgentException"/> that starts with <paramref name="failure"/>.
    /// </summary>
    public static int OpenOrCreate(string root, string path, string failure)
    {
        int rootFd = Native.open(root, DirectoryFlags);
        if (rootFd < 0)
            throw new AgentException(
                $"{failure}: could not open {root}: {Native.ErrnoText(Native.Errno)}."
            );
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
                    // One that already exists is fine.
                    if (
                        Native.mkdirat(parent, part, Native.Mode755) != 0
                        && Native.Errno != Native.EEXIST
                    )
                        throw new AgentException(
                            $"{failure}: could not create {prefix}: {Native.ErrnoText(Native.Errno)}."
                        );
                    fd = OpenInRoot(rootFd, prefix);
                }
                if (fd < 0)
                    throw OpenFailure(Native.Errno, prefix, failure);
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

    /// <summary>The directory's fd, or -1 with errno set.</summary>
    private static int OpenInRoot(int rootFd, string path) =>
        Native.OpenAt2(
            rootFd,
            path,
            DirectoryFlags,
            Native.RESOLVE_IN_ROOT | Native.RESOLVE_NO_MAGICLINKS
        );

    private static AgentException OpenFailure(int errno, string prefix, string failure) =>
        new(
            errno is Native.ENOENT or Native.ENOTDIR
                ? $"{failure}: {prefix} exists in the image but is not a directory (or is a broken symlink)."
                : $"{failure}: could not open {prefix}: {Native.ErrnoText(errno)} (errno {errno})."
        );
}
