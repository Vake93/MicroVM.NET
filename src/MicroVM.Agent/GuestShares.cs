using System.Runtime.Versioning;
using Grpc.Core;

namespace MicroVM.Agent;

/// <summary>
/// Mounts virtio-fs shares inside the image's root (SPEC section 10), and unmounts them at shutdown. Mount points
/// are resolved and created with openat2(RESOLVE_IN_ROOT), so an image's symlinks (e.g. /var/run -> /run) resolve
/// inside the image instead of in the agent's own file system.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class GuestShares
{
    static readonly Lock Gate = new();
    static readonly List<string> Mounted = []; // agent-side paths, in mount order

    public static void Mount(IReadOnlyList<V1.Mount> mounts, string root)
    {
        // Parents first, so a share nested in another lands inside it.
        foreach (var m in mounts.OrderBy(m => m.GuestPath.Count(c => c == '/')))
        {
            var path = Validate(m);
            var fd = OpenOrCreateDirectory(root, path);
            try
            {
                var flags = m.ReadOnly ? Native.MS_RDONLY : 0;
                // The O_PATH fd names the directory exactly as resolved; mount(2) follows the magic link.
                if (Native.mount(m.Tag, $"/proc/self/fd/{fd}", "virtiofs", flags, null) != 0)
                {
                    var errno = Native.Errno;
                    throw Error(
                        StatusCode.FailedPrecondition,
                        $"Mounting share {m.Tag} at {path} failed: {Native.ErrnoText(errno)} (errno {errno})."
                    );
                }
                var mountPoint = new FileInfo($"/proc/self/fd/{fd}").LinkTarget
                    ?? throw Error(
                        StatusCode.Internal,
                        $"Could not read where share {m.Tag} was mounted."
                    );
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
        for (var i = mounted.Length - 1; i >= 0; i--)
            if (Native.umount2(mounted[i], 0) != 0)
                Native.umount2(mounted[i], Native.MNT_DETACH); // still busy: detach, and let sync flush it
    }

    static string Validate(V1.Mount m)
    {
        if (m.Kind != V1.Mount.Types.Kind.Virtiofs)
            throw Error(StatusCode.InvalidArgument, $"Unsupported mount kind {m.Kind}.");
        if (m.Tag.Length == 0 || m.Tag.Length > 36 || !m.Tag.All(char.IsAsciiLetterOrDigit))
            throw Error(StatusCode.InvalidArgument, $"Invalid share tag '{m.Tag}'.");
        var parts = m.GuestPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (
            !m.GuestPath.StartsWith('/')
            || parts.Length == 0
            || parts.Any(p => p is "." or "..")
            || m.GuestPath.Contains('\0', StringComparison.Ordinal)
        )
            throw Error(
                StatusCode.InvalidArgument,
                $"Invalid guest path '{m.GuestPath}' for share {m.Tag}."
            );
        return "/" + string.Join('/', parts);
    }

    /// <summary>mkdir -p of <paramref name="path"/> inside <paramref name="root"/>. Returns an O_PATH fd.</summary>
    static int OpenOrCreateDirectory(string root, string path)
    {
        const int flags = Native.O_PATH | Native.O_DIRECTORY | Native.O_CLOEXEC;
        const ulong resolve = Native.RESOLVE_IN_ROOT | Native.RESOLVE_NO_MAGICLINKS;
        var rootFd = Native.open(root, flags);
        if (rootFd < 0)
            throw Error(
                StatusCode.Internal,
                $"Could not open {root}: {Native.ErrnoText(Native.Errno)}."
            );
        var parent = rootFd;
        try
        {
            var prefix = "";
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                prefix += "/" + part;
                var fd = Native.OpenAt2(rootFd, prefix, flags, resolve);
                if (fd < 0 && Native.Errno == Native.ENOENT)
                {
                    if (
                        Native.mkdirat(
                            parent,
                            part,
                            0x1ED /* 0755 */
                        ) != 0
                        && Native.Errno != Native.EEXIST
                    )
                        throw Error(
                            StatusCode.FailedPrecondition,
                            $"Could not create the mount point {prefix}: {Native.ErrnoText(Native.Errno)}."
                        );
                    fd = Native.OpenAt2(rootFd, prefix, flags, resolve);
                }
                if (fd < 0)
                {
                    var errno = Native.Errno;
                    throw Error(
                        StatusCode.FailedPrecondition,
                        errno is Native.ENOENT or Native.ENOTDIR
                            ? $"{prefix} exists in the image but is not a directory (or is a broken symlink), so the share can't be mounted at {path}."
                            : $"Could not open the mount point {prefix}: {Native.ErrnoText(errno)} (errno {errno})."
                    );
                }
                if (parent != rootFd)
                    Native.close(parent);
                parent = fd;
            }
            var result = parent;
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

    static RpcException Error(StatusCode code, string message) => new(new Status(code, message));
}
