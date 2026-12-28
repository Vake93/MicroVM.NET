namespace MicroVM.Agent;

/// <summary>
/// Mounts virtio-fs shares inside the image's root (SPEC section 10) and unmounts them at shutdown. Mount points use
/// openat2(RESOLVE_IN_ROOT) so the image's symlinks resolve inside the image, not in the agent's file system.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class GuestShares
{
    private static readonly Lock Gate = new();
    private static readonly List<string> Mounted = []; // agent-side paths, in mount order

    public static void Mount(IReadOnlyList<ShareMount> mounts, string root)
    {
        // Parents first, so a share nested in another lands inside it.
        foreach (ShareMount m in mounts.OrderBy(m => m.GuestPath.Count(c => c == '/')))
        {
            string path = Validate(m);
            int fd = ImageFolder.OpenOrCreate(
                root,
                path,
                $"Could not mount share {m.Tag} at {path}"
            );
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

    private static string Validate(ShareMount m)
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

    private static AgentException Error(string message) => new(message);
}
