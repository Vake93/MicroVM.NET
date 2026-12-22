using System.Runtime.CompilerServices;

namespace MicroVM.Images;

/// <summary>
/// Writes the flattened image as a cpio archive with every path under rootfs/. Extended attributes, including
/// file capabilities, are lost in this format (SPEC section 7).
/// </summary>
internal sealed class InitramfsWriter(CpioWriter cpio) : IRootfsWriter
{
    public const string Prefix = "rootfs";

    readonly ConditionalWeakTable<Inode, StrongBox<uint>> _inos = [];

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
        cpio.WriteHeader(
            Full(path),
            type | (uint)meta.Mode,
            (uint)meta.Uid,
            (uint)meta.Gid,
            1,
            CpioWriter.Time(meta.MTime),
            0,
            cpio.NewIno(),
            (uint)meta.DevMajor,
            (uint)meta.DevMinor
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

    public void AddHardLink(string path, string existingPath, Inode meta) =>
        Header(Full(path), CpioWriter.TypeFile, meta, (uint)meta.LinkCount, 0, Ino(meta));

    void Header(string name, uint type, Inode meta, uint nlink, long size, uint? ino = null) =>
        cpio.WriteHeader(
            name,
            type | (uint)meta.Mode,
            (uint)meta.Uid,
            (uint)meta.Gid,
            nlink,
            CpioWriter.Time(meta.MTime),
            size,
            ino ?? cpio.NewIno()
        );

    uint Ino(Inode meta) => _inos.GetValue(meta, _ => new StrongBox<uint>(cpio.NewIno())).Value;

    static string Full(string path) => Prefix + "/" + path;

    /// <summary>
    /// Our own archive, unpacked first: /init (the agent), basic device nodes, and mount points. The device nodes
    /// must exist before the agent mounts devtmpfs: the .NET runtime opens /dev/urandom at startup and, if it is
    /// missing then, its secure random calls fail for good.
    /// </summary>
    /// <param name="imageFollows">
    /// The image follows under /rootfs in a second archive, whose root entry creates /rootfs. Otherwise this
    /// archive creates an empty /rootfs for the agent to mount the image on. Not both: the kernel applies directory
    /// times oldest last, so a second /rootfs entry here would replace the image root's mtime.
    /// </param>
    /// <param name="init">The agent binary, read from its position for <paramref name="initSize"/> bytes. Streamed,
    /// so the agent (about 12 MB) is never held in memory.</param>
    public static async Task WriteBaseArchiveAsync(
        CpioWriter cpio,
        Stream init,
        long initSize,
        bool imageFollows,
        CancellationToken ct
    )
    {
        const uint dir = CpioWriter.TypeDir | 0x1ED; // 0755
        string[] dirs = imageFollows
            ? ["dev", "proc", "sys", "tmp"]
            : ["dev", "proc", "sys", "tmp", Prefix];
        foreach (string d in dirs)
            cpio.WriteHeader(d, dir, 0, 0, 2, 0, 0, cpio.NewIno());
        cpio.WriteHeader(
            "dev/console",
            CpioWriter.TypeChar | 0x180,
            0,
            0,
            1,
            0,
            0,
            cpio.NewIno(),
            5,
            1
        ); // 0600, char 5:1
        foreach (
            (string? name, uint minor) in new[]
            {
                ("null", 3u),
                ("zero", 5u),
                ("random", 8u),
                ("urandom", 9u),
            }
        )
            cpio.WriteHeader(
                "dev/" + name,
                CpioWriter.TypeChar | 0x1B6,
                0,
                0,
                1,
                0,
                0,
                cpio.NewIno(),
                1,
                minor
            ); // 0666, char 1:minor
        cpio.WriteHeader("init", CpioWriter.TypeFile | 0x1ED, 0, 0, 1, 0, initSize, cpio.NewIno());
        await cpio.WriteDataAsync(init, initSize, ct).ConfigureAwait(false);
        cpio.WriteTrailer();
    }
}
