namespace MicroVM.Images;

/// <summary>Receives the flattened image. Paths are relative to the image root, '/'-separated, without a leading slash.</summary>
/// <remarks>
/// Order: the root, then every directory (parents before children), then symlinks and special files, then regular
/// files. Anything but a directory can have several names: it arrives once, and <see cref="AddHardLink"/> follows for each
/// other name.
/// </remarks>
internal interface IRootfsWriter
{
    void AddRoot(Inode meta);
    void AddDirectory(string path, Inode meta);
    void AddSymlink(string path, Inode meta);
    void AddSpecial(string path, Inode meta);
    Task AddFileAsync(string path, Inode meta, Stream content, CancellationToken ct);
    void AddHardLink(string path, string existingPath, Inode meta);
}
