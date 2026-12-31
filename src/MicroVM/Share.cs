namespace MicroVM;

/// <summary>
/// A host folder shared with the guest (virtio-fs). <paramref name="HostPath"/> may be relative or long; on Windows,
/// network and device paths are not supported. <paramref name="GuestPath"/> is absolute; missing folders are created.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The guest acts on the files as the host user who started the VM. Linux permissions are not enforced
/// against the host: guest root, or any guest user, can change anything that user can.</item>
/// <item>Symlinks made in the guest resolve in the guest. A junction or symlink on the host that points out of
/// the folder is not followed by the guest.</item>
/// <item>File-change notifications don't cross into the guest, so file watchers there must poll.</item>
/// <item>Linux and macOS hosts: modes and owners are the host files' own, as with <c>docker run -v</c>. Host
/// programs do follow symlinks the guest creates, so don't let them trust links in a folder the guest writes
/// to.</item>
/// <item>macOS: new files take the folder's group. APFS is case-insensitive by default, and treats the composed
/// and decomposed forms of a name as one. On FAT32 or exFAT, creating a symlink fails with "Operation not
/// permitted".</item>
/// <item>Windows, NTFS: guest <c>chmod</c> and <c>chown</c> are stored as extended attributes on your files.</item>
/// <item>Windows, FAT32 or exFAT: there is nowhere to store them, so every file shows as mode 777 owned by root,
/// <c>chmod</c> and <c>chown</c> succeed without effect, and creating a symlink fails with "Operation not
/// permitted".</item>
/// <item>Windows: NTFS is case-insensitive by default, so two names that differ only in case are the same
/// file.</item>
/// <item>Windows: names it doesn't allow (such as <c>a:b</c> or <c>x?</c>) work in the guest; on the host the
/// reserved characters appear as private-use characters, as with WSL.</item>
/// <item>Windows: programs there can't follow symlinks made in the guest.</item>
/// <item>Windows: a file another program has open without sharing gives "Permission denied" in the guest.</item>
/// </list>
/// </remarks>
public sealed record Share(string HostPath, string GuestPath)
{
    /// <summary>Enforced by the host as well as the guest mount: guest root can't write even after remounting.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// An absolute Linux path without empty or "." parts. ".." is rejected, not resolved, so the mount point is what
    /// the caller wrote; so is "/". <paramref name="index"/> names the share in messages.
    /// </summary>
    internal static string NormalizeGuestPath(string? path, int index)
    {
        ArgumentException Bad(string why) =>
            new($"Shares[{index}]: guest path '{path}' {why}", nameof(LinuxVmOptions.Shares));

        if (string.IsNullOrEmpty(path))
            throw Bad("is empty.");
        if (path[0] != '/')
            throw Bad("must be absolute (start with /).");
        if (path.Contains('\0', StringComparison.Ordinal))
            throw Bad("contains a NUL character.");
        string[] parts =
        [
            .. path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."),
        ];
        if (parts.Contains(".."))
            throw Bad("must not contain '..'.");
        if (parts.Length == 0)
            throw Bad("can't be /: a share can't replace the image's root.");
        return "/" + string.Join('/', parts);
    }
}
