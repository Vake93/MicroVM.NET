using System.Runtime.CompilerServices;
using System.Text;
using MicroVM.Images;

namespace MicroVM.Debug;

/// <summary>
/// Writes the flattened image as a cpio archive with every path under rootfs/. Extended attributes, including
/// file capabilities, are lost in this format (SPEC section 7).
/// </summary>
internal sealed class InitramfsWriter(CpioWriter cpio) : IRootfsWriter
{
    private const string Prefix = AgentArchive.Rootfs;

    private readonly ConditionalWeakTable<Inode, StrongBox<uint>> _inos = [];

    public void AddRoot(Inode meta) => Header(Prefix, CpioWriter.TypeDir, meta, 2, 0);

    public void AddDirectory(string path, Inode meta) =>
        Header(Full(path), CpioWriter.TypeDir, meta, 2, 0);

    public void AddSymlink(string path, Inode meta)
    {
        byte[] target = Encoding.UTF8.GetBytes(
            meta.LinkTarget
                ?? throw new ArgumentException($"Symlink '{path}' has no target.", nameof(meta))
        );
        Header(Full(path), CpioWriter.TypeSymlink, meta, 1, target.Length);
        cpio.WriteData(target);
    }

    public void AddSpecial(string path, Inode meta)
    {
        uint type = meta.Kind switch
        {
            NodeKind.CharDevice => CpioWriter.TypeChar,
            NodeKind.BlockDevice => CpioWriter.TypeBlock,
            NodeKind.Fifo => CpioWriter.TypeFifo,
            _ => throw new ArgumentException($"not a special file: {meta.Kind}"),
        };
        Header(
            Full(path),
            type,
            meta,
            (uint)Math.Max(1, meta.LinkCount),
            0,
            Ino(meta),
            rdevMajor: (uint)meta.DevMajor,
            rdevMinor: (uint)meta.DevMinor
        );
    }

    public async Task AddFileAsync(string path, Inode meta, Stream content, CancellationToken ct)
    {
        // The kernel links later names with the same inode number when nlink >= 2. The first name carries the data.
        Header(
            Full(path),
            CpioWriter.TypeFile,
            meta,
            (uint)Math.Max(1, meta.LinkCount),
            meta.Size,
            Ino(meta)
        );
        await cpio.WriteDataAsync(content, meta.Size, ct).ConfigureAwait(false);
    }

    public void AddHardLink(string path, string existingPath, Inode meta)
    {
        if (meta.Kind == NodeKind.File)
            Header(Full(path), CpioWriter.TypeFile, meta, (uint)meta.LinkCount, 0, Ino(meta));
        else if (meta.Kind == NodeKind.Symlink)
            AddSymlink(path, meta); // a copy: the kernel doesn't link symlinks from an initramfs
        else
            AddSpecial(path, meta);
    }

    private static string Full(string path) => Prefix + "/" + path;

    /// <summary>A header with the image's metadata. A new inode number unless <paramref name="ino"/> gives one.</summary>
    private void Header(
        string name,
        uint type,
        Inode meta,
        uint nlink,
        long size,
        uint? ino = null,
        uint rdevMajor = 0,
        uint rdevMinor = 0
    ) =>
        cpio.WriteHeader(
            name,
            type | (uint)meta.Mode,
            (uint)meta.Uid,
            (uint)meta.Gid,
            nlink,
            CpioWriter.Time(meta.MTime),
            size,
            ino ?? cpio.NewIno(),
            rdevMajor,
            rdevMinor
        );

    private uint Ino(Inode meta) =>
        _inos.GetValue(meta, _ => new StrongBox<uint>(cpio.NewIno())).Value;
}
