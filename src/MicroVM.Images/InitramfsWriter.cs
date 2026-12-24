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
        Header(
            Full(path),
            type,
            meta,
            1,
            0,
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

    public void AddHardLink(string path, string existingPath, Inode meta) =>
        Header(Full(path), CpioWriter.TypeFile, meta, (uint)meta.LinkCount, 0, Ino(meta));

    /// <summary>A header with the image's metadata. A new inode number unless <paramref name="ino"/> gives one.</summary>
    void Header(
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

    uint Ino(Inode meta) => _inos.GetValue(meta, _ => new StrongBox<uint>(cpio.NewIno())).Value;

    static string Full(string path) => Prefix + "/" + path;

    /// <summary>
    /// Our own archive, unpacked first: /init (the agent), device nodes and mount points. The nodes must exist before
    /// the agent mounts devtmpfs: .NET opens /dev/urandom at startup, and if it's missing, secure random fails for good.
    /// </summary>
    /// <param name="imageFollows">
    /// The image follows under /rootfs in a second archive that creates /rootfs; otherwise this archive creates an
    /// empty one. Not both: a second /rootfs entry would replace the image root's mtime.
    /// </param>
    /// <param name="init">The agent binary, streamed from its position for <paramref name="initSize"/> bytes.</param>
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
        void CharDevice(string path, uint mode, uint major, uint minor) =>
            cpio.WriteHeader(
                path,
                CpioWriter.TypeChar | mode,
                0,
                0,
                1,
                0,
                0,
                cpio.NewIno(),
                major,
                minor
            );

        CharDevice("dev/console", 0x180, 5, 1); // 0600
        const uint everyone = 0x1B6; // 0666
        CharDevice("dev/null", everyone, 1, 3);
        CharDevice("dev/zero", everyone, 1, 5);
        CharDevice("dev/random", everyone, 1, 8);
        CharDevice("dev/urandom", everyone, 1, 9);
        cpio.WriteHeader("init", CpioWriter.TypeFile | 0x1ED, 0, 0, 1, 0, initSize, cpio.NewIno());
        await cpio.WriteDataAsync(init, initSize, ct).ConfigureAwait(false);
        cpio.WriteTrailer();
    }
}
