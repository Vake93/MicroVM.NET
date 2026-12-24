using System.Security.Cryptography;

namespace MicroVM.UnitTests.Images;

/// <summary>One entry of a file tree, as compared between our flattened images and other tools'.</summary>
internal sealed record Rec(string Type, int Mode, int Uid, int Gid, string? Link, string? Hash);

/// <summary>Records a flattened tree as <see cref="Rec"/>s, with a hash in place of each file's content.</summary>
internal sealed class HashingWriter : IRootfsWriter
{
    public Dictionary<string, Rec> Records { get; } = new(StringComparer.Ordinal);

    public static async Task<string> HashAsync(Stream? s, CancellationToken ct) =>
        s is null
            ? Convert.ToHexStringLower(SHA256.HashData([]))
            : Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));

    public void AddRoot(Inode meta) { }

    public void AddDirectory(string path, Inode m) =>
        Records[path] = new("dir", m.Mode, m.Uid, m.Gid, null, null);

    public void AddSymlink(string path, Inode m) =>
        Records[path] = new("symlink", m.Mode, m.Uid, m.Gid, m.LinkTarget, null);

    public void AddSpecial(string path, Inode m) =>
        Records[path] = new(
            m.Kind switch
            {
                NodeKind.CharDevice => "char",
                NodeKind.BlockDevice => "block",
                _ => "fifo",
            },
            m.Mode,
            m.Uid,
            m.Gid,
            null,
            null
        );

    public async Task AddFileAsync(string path, Inode m, Stream content, CancellationToken ct) =>
        Records[path] = new("file", m.Mode, m.Uid, m.Gid, null, await HashAsync(content, ct));

    public void AddHardLink(string path, string existingPath, Inode m) =>
        Records[path] = Records[existingPath];
}
