using System.Buffers.Binary;

namespace MicroVM.Images;

/// <summary>
/// Writes the flattened image as an uncompressed EROFS file system, with extended attributes (SPEC D8, M5). The
/// format follows the kernel's <c>fs/erofs/erofs_fs.h</c> (GPL-2.0-only OR Apache-2.0) at the pinned 6.18 kernel.
/// </summary>
/// <remarks>
/// <para>
/// Layout, in 4 KiB blocks: block 0 holds the superblock; file data follows in the order files arrive, so content
/// streams straight from the layers; then full directory blocks; then the metadata area (meta_blkaddr), which
/// holds every inode with its xattrs and inline tail. Metadata comes last because its size is known only once
/// every file has arrived.
/// </para>
/// <para>
/// Every inode is the 64-byte extended form: 32-bit uid and gid, 64-bit size, mtime with nanoseconds. Data is
/// flat: full blocks at a start block, and the last partial block either in its own block (FLAT_PLAIN) or inline
/// after the inode (FLAT_INLINE). Inline data must not cross a block boundary, so an inode is moved to the next
/// block when its inline part would. Xattrs are all inline; there is no shared xattr area.
/// </para>
/// </remarks>
internal sealed class ErofsWriter : IRootfsWriter
{
    public const int BlockBits = 12;
    public const int BlockSize = 1 << BlockBits;

    const uint Magic = 0xE0F5E1E2;
    const int SuperOffset = 1024;
    const int SuperSize = 128;
    const int InodeSize = 64; // erofs_inode_extended
    const int SlotSize = 32; // nid = offset in the metadata area / 32
    const int DirentSize = 12;
    const int XattrHeaderSize = 12; // erofs_xattr_ibody_header
    const uint NullAddr = 0xFFFFFFFF;

    const ushort LayoutFlatPlain = 0;
    const ushort LayoutFlatInline = 2;

    /// <summary>Source of padding: every gap the writer fills is shorter than a block, but it loops if not.</summary>
    static readonly byte[] Zeros = new byte[BlockSize];

    readonly Stream _out;
    readonly byte[] _uuid;

    /// <summary>One buffer for every file's content, rather than one per file.</summary>
    readonly byte[] _copyBuffer = new byte[128 << 10];
    readonly long _inlineBudget;
    long _inlineBytes;
    long _dataBlock = 1; // block 0 holds the superblock
    readonly Node _root;
    readonly Dictionary<string, Node> _dirs = new(StringComparer.Ordinal);
    readonly Dictionary<Inode, Node> _files = new(ReferenceEqualityComparer.Instance);
    readonly List<Node> _nodes = [];
    bool _finished;

    /// <param name="output">A seekable, empty stream. The writer does not dispose it.</param>
    /// <param name="root">The image root's metadata.</param>
    /// <param name="uuid">16 bytes for the volume UUID; derive it from the image so the output is reproducible.</param>
    /// <param name="inlineBudget">
    /// Bytes of file tails and symlink targets held in memory until the metadata is written. Past it, tails get a
    /// block of their own.
    /// </param>
    public ErofsWriter(Stream output, byte[]? uuid = null, long inlineBudget = 64 << 20)
    {
        if (!output.CanSeek || !output.CanWrite)
            throw new ArgumentException(
                "The output must be seekable and writable.",
                nameof(output)
            );
        if (uuid is not null && uuid.Length != 16)
            throw new ArgumentException("A UUID has 16 bytes.", nameof(uuid));
        _out = output;
        _uuid = uuid ?? new byte[16];
        _inlineBudget = inlineBudget;
        _root = new Node(
            new Inode
            {
                Kind = NodeKind.Directory,
                Mode = 0x1ED,
                Uid = 0,
                Gid = 0,
                MTime = DateTimeOffset.UnixEpoch,
            }
        )
        {
            Children = [],
        };
        _root.Parent = _root;
        _dirs[""] = _root;
        _nodes.Add(_root);
        _out.SetLength(0);
        _out.Write(new byte[BlockSize]); // block 0; the superblock is filled in last
    }

    /// <summary>Size of the image written so far, in bytes.</summary>
    public long Length => _out.Length;

    public void AddRoot(Inode meta) => _root.Meta = meta;

    public void AddDirectory(string path, Inode meta)
    {
        (Node parent, byte[] name) = Locate(path);
        Node dir = new(meta) { Children = [], Parent = parent };
        Add(parent, name, dir);
        _dirs[path] = dir;
    }

    public void AddSymlink(string path, Inode meta)
    {
        byte[] target = Encoding.UTF8.GetBytes(
            meta.LinkTarget
                ?? throw new ArgumentException($"Symlink '{path}' has no target.", nameof(meta))
        );
        (Node parent, byte[] name) = Locate(path);
        Node link = new(meta) { Size = target.Length };
        Add(parent, name, link);
        if (TryInline(link, target.Length))
            link.Inline = target;
        else
            WriteDataBlocks(link, target);
    }

    public void AddSpecial(string path, Inode meta)
    {
        if (meta.Kind is not (NodeKind.CharDevice or NodeKind.BlockDevice or NodeKind.Fifo))
            throw new ArgumentException($"not a special file: {meta.Kind}", nameof(meta));
        (Node parent, byte[] name) = Locate(path);
        Add(parent, name, new Node(meta));
    }

    public async Task AddFileAsync(string path, Inode meta, Stream content, CancellationToken ct)
    {
        (Node parent, byte[] name) = Locate(path);
        Node file = new(meta) { Size = meta.Size };
        Add(parent, name, file);
        _files[meta] = file;

        long full = meta.Size / BlockSize;
        int tail = (int)(meta.Size % BlockSize);
        bool inline = tail > 0 && TryInline(file, tail);
        long blocks = inline ? full : full + (tail > 0 ? 1 : 0);
        file.StartBlock = blocks > 0 ? _dataBlock : NullAddr;
        try
        {
            await CopyAsync(content, full * BlockSize + (inline ? 0 : tail), ct)
                .ConfigureAwait(false);
            if (inline)
            {
                file.Inline = new byte[tail];
                await content.ReadExactlyAsync(file.Inline, ct).ConfigureAwait(false);
            }
            else if (tail > 0)
                await PadAsync(BlockSize - tail, ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException e)
        {
            throw new ImagePipelineException(
                $"'{path}' ended before its size of {meta.Size} bytes.",
                e
            );
        }
        _dataBlock += blocks;
    }

    public void AddHardLink(string path, string existingPath, Inode meta)
    {
        if (!_files.TryGetValue(meta, out Node? file))
            throw new ArgumentException(
                $"Hard link '{path}': '{existingPath}' has not been written.",
                nameof(meta)
            );
        (Node parent, byte[] name) = Locate(path);
        parent.Entries.Add((name, file));
    }

    /// <summary>Writes the directories, the metadata and the superblock. Returns the image size in bytes.</summary>
    public async Task<long> FinishAsync(CancellationToken ct)
    {
        if (_finished)
            throw new InvalidOperationException("The image is already finished.");
        _finished = true;

        // 1. Directory contents: sorted entries packed into blocks. Their size does not depend on nids.
        foreach (Node dir in _nodes.Where(n => n.Children is not null))
            LayOutDirectory(dir);

        // 2. Full directory blocks go after the file data.
        foreach (Node dir in _nodes.Where(n => n.Children is not null))
        {
            int full = dir.DirBlocks.Count - (dir.InlineDir ? 1 : 0);
            dir.StartBlock = full > 0 ? _dataBlock : NullAddr;
            _dataBlock += full;
        }
        long metaBlock = _dataBlock;

        // 3. Metadata layout: nids. nid 0 stays unused, so no inode number is 0; the root is nid 1, which also
        // fits the superblock's 16-bit root nid.
        long offset = SlotSize;
        uint ino = 1;
        foreach (Node n in _nodes)
        {
            n.XattrBody = EncodeXattrs(n.Meta.Xattrs);
            int inlineLength = n.Children is not null
                ? (n.InlineDir ? n.DirBlocks[^1].Used : 0)
                : n.Inline?.Length ?? 0;
            int total = InodeSize + n.XattrBody.Length + inlineLength;
            offset = Align(offset, SlotSize);
            if (total <= BlockSize && offset % BlockSize + total > BlockSize)
                offset = Align(offset, BlockSize);
            n.Nid = offset / SlotSize;
            n.Ino = ino++;
            offset += total;
        }
        long metaBlocks = (offset + BlockSize - 1) / BlockSize;

        // 4. Directory blocks, now that nids are known.
        _out.Position = _out.Length;
        foreach (Node dir in _nodes.Where(n => n.Children is not null))
        {
            for (int b = 0; b < dir.DirBlocks.Count; b++)
            {
                DirBlock block = dir.DirBlocks[b];
                bool last = b == dir.DirBlocks.Count - 1;
                byte[] bytes = BuildDirBlock(
                    dir,
                    block,
                    last && dir.InlineDir ? block.Used : BlockSize
                );
                if (last && dir.InlineDir)
                    dir.Inline = bytes;
                else
                    await _out.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
        }
        if (_out.Position != metaBlock * BlockSize)
            throw new InvalidOperationException(
                "Directory blocks did not end at the metadata area."
            );

        // 5. The metadata area.
        long start = _out.Position;
        foreach (Node n in _nodes)
        {
            long at = start + n.Nid * SlotSize;
            if (_out.Position < at)
                await PadAsync(at - _out.Position, ct).ConfigureAwait(false);
            await _out.WriteAsync(BuildInode(n), ct).ConfigureAwait(false);
            await _out.WriteAsync(n.XattrBody, ct).ConfigureAwait(false);
            if (n.Inline is not null)
                await _out.WriteAsync(n.Inline, ct).ConfigureAwait(false);
        }
        long end = (metaBlock + metaBlocks) * BlockSize;
        if (_out.Position < end)
            await PadAsync(end - _out.Position, ct).ConfigureAwait(false);

        // 6. The superblock.
        byte[] sb = new byte[SuperSize];
        Span<byte> s = sb;
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..], Magic);
        s[12] = BlockBits;
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..], checked((ushort)_root.Nid));
        BinaryPrimitives.WriteUInt64LittleEndian(s[16..], (ulong)_nodes.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(s[36..], checked((uint)(end / BlockSize)));
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..], checked((uint)metaBlock));
        _uuid.CopyTo(s[48..]);
        _out.Position = SuperOffset;
        await _out.WriteAsync(sb, ct).ConfigureAwait(false);
        await _out.FlushAsync(ct).ConfigureAwait(false);
        _out.Position = end;
        return end;
    }

    (Node Parent, byte[] Name) Locate(string path)
    {
        if (_finished)
            throw new InvalidOperationException("The image is already finished.");
        int slash = path.LastIndexOf('/');
        string parentPath = slash < 0 ? "" : path[..slash];
        byte[] name = Encoding.UTF8.GetBytes(path[(slash + 1)..]);
        if (name.Length is 0 or > 255)
            throw new ImagePipelineException(
                $"'{path}': a name must have 1 to 255 bytes in EROFS."
            );
        if (!_dirs.TryGetValue(parentPath, out Node? parent))
            throw new ArgumentException($"'{path}': the parent directory has not been written.");
        return (parent, name);
    }

    void Add(Node parent, byte[] name, Node node)
    {
        parent.Entries.Add((name, node));
        _nodes.Add(node);
    }

    /// <summary>Whether <paramref name="length"/> bytes can go inline after the inode. Reserves them if so.</summary>
    bool TryInline(Node node, int length)
    {
        if (
            length <= 0
            || InodeSize + XattrSize(node.Meta.Xattrs) + length > BlockSize
            || _inlineBytes + length > _inlineBudget
        )
            return false;
        _inlineBytes += length;
        return true;
    }

    void WriteDataBlocks(Node node, byte[] data)
    {
        long blocks = (data.Length + BlockSize - 1) / BlockSize;
        node.StartBlock = blocks > 0 ? _dataBlock : NullAddr;
        _out.Write(data);
        _out.Write(Zeros.AsSpan(0, (int)(blocks * BlockSize - data.Length)));
        _dataBlock += blocks;
    }

    async Task PadAsync(long count, CancellationToken ct)
    {
        while (count > 0)
        {
            int n = (int)Math.Min(count, Zeros.Length);
            await _out.WriteAsync(Zeros.AsMemory(0, n), ct).ConfigureAwait(false);
            count -= n;
        }
    }

    async Task CopyAsync(Stream content, long count, CancellationToken ct)
    {
        byte[] buffer = _copyBuffer;
        while (count > 0)
        {
            int n = await content
                .ReadAsync(buffer.AsMemory(0, (int)Math.Min(count, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException();
            await _out.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            count -= n;
        }
    }

    static long Align(long value, int to) => (value + to - 1) / to * to;

    static int Compare(byte[] a, byte[] b) => a.AsSpan().SequenceCompareTo(b);

    /// <summary>"." and ".." and the children, sorted by name bytes, packed greedily into blocks.</summary>
    static void LayOutDirectory(Node dir)
    {
        (byte[] Name, Node Child)[] entries =
        [
            ("."u8.ToArray(), dir),
            (".."u8.ToArray(), dir.Parent ?? dir),
            .. dir.Entries,
        ];
        Array.Sort(entries, (x, y) => Compare(x.Name, y.Name));
        dir.Sorted = entries;

        int first = 0;
        int used = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            int need = DirentSize + entries[i].Name.Length;
            if (used + need > BlockSize)
            {
                dir.DirBlocks.Add(new DirBlock(first, i - first, used));
                first = i;
                used = 0;
            }
            used += need;
        }
        dir.DirBlocks.Add(new DirBlock(first, entries.Length - first, used));
        DirBlock last = dir.DirBlocks[^1];
        dir.Size = (long)(dir.DirBlocks.Count - 1) * BlockSize + last.Used;
        dir.InlineDir =
            last.Used < BlockSize
            && InodeSize + XattrSize(dir.Meta.Xattrs) + last.Used <= BlockSize;
        dir.Nlink = 2 + dir.Entries.Count(e => e.Child.Children is not null);
    }

    static byte[] BuildDirBlock(Node dir, DirBlock block, int size)
    {
        byte[] bytes = new byte[size];
        int nameOff = block.Count * DirentSize;
        for (int i = 0; i < block.Count; i++)
        {
            (byte[] name, Node child) = dir.Sorted[block.First + i];
            Span<byte> d = bytes.AsSpan(i * DirentSize, DirentSize);
            BinaryPrimitives.WriteUInt64LittleEndian(d, (ulong)child.Nid);
            BinaryPrimitives.WriteUInt16LittleEndian(d[8..], checked((ushort)nameOff));
            d[10] = FileType(child.Meta.Kind);
            name.CopyTo(bytes, nameOff);
            nameOff += name.Length;
        }
        return bytes;
    }

    /// <summary>The kernel's FT_* values.</summary>
    static byte FileType(NodeKind kind) =>
        kind switch
        {
            NodeKind.File => 1,
            NodeKind.Directory => 2,
            NodeKind.CharDevice => 3,
            NodeKind.BlockDevice => 4,
            NodeKind.Fifo => 5,
            NodeKind.Symlink => 7,
            _ => 0,
        };

    static ushort TypeBits(NodeKind kind) =>
        kind switch
        {
            NodeKind.Directory => 0x4000,
            NodeKind.File => 0x8000,
            NodeKind.Symlink => 0xA000,
            NodeKind.CharDevice => 0x2000,
            NodeKind.BlockDevice => 0x6000,
            NodeKind.Fifo => 0x1000,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

    static byte[] BuildInode(Node n)
    {
        Inode m = n.Meta;
        byte[] bytes = new byte[InodeSize];
        Span<byte> b = bytes;
        bool hasData = m.Kind is NodeKind.File or NodeKind.Directory or NodeKind.Symlink;
        ushort layout = n.Inline is not null ? LayoutFlatInline : LayoutFlatPlain;
        BinaryPrimitives.WriteUInt16LittleEndian(b[0..], (ushort)(1 | (layout << 1))); // extended
        BinaryPrimitives.WriteUInt16LittleEndian(
            b[2..],
            (ushort)(n.XattrBody.Length == 0 ? 0 : (n.XattrBody.Length - XattrHeaderSize) / 4 + 1)
        );
        BinaryPrimitives.WriteUInt16LittleEndian(
            b[4..],
            (ushort)(TypeBits(m.Kind) | (m.Mode & 0xFFF))
        );
        // b[6..8]: startblk_hi, 0
        BinaryPrimitives.WriteUInt64LittleEndian(b[8..], (ulong)(hasData ? n.Size : 0));
        uint iu =
            hasData ? (uint)n.StartBlock
            : m.Kind is NodeKind.CharDevice or NodeKind.BlockDevice
                ? EncodeDev(m.DevMajor, m.DevMinor)
            : 0;
        BinaryPrimitives.WriteUInt32LittleEndian(b[16..], iu);
        BinaryPrimitives.WriteUInt32LittleEndian(b[20..], n.Ino);
        BinaryPrimitives.WriteUInt32LittleEndian(b[24..], (uint)m.Uid);
        BinaryPrimitives.WriteUInt32LittleEndian(b[28..], (uint)m.Gid);
        long ticks = m.MTime.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        long seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long rem);
        if (rem < 0)
        {
            seconds--;
            rem += TimeSpan.TicksPerSecond;
        }
        BinaryPrimitives.WriteInt64LittleEndian(b[32..], seconds);
        BinaryPrimitives.WriteUInt32LittleEndian(b[40..], (uint)(rem * 100));
        int nlink = m.Kind switch
        {
            NodeKind.Directory => n.Nlink,
            NodeKind.File => Math.Max(1, m.LinkCount),
            _ => 1,
        };
        BinaryPrimitives.WriteUInt32LittleEndian(b[44..], (uint)nlink);
        return bytes;
    }

    /// <summary>The kernel's new_encode_dev.</summary>
    static uint EncodeDev(int major, int minor) =>
        (uint)((minor & 0xFF) | (major << 8) | ((minor & ~0xFF) << 12));

    static readonly (string Prefix, byte Index)[] Prefixes =
    [
        ("system.posix_acl_access", 2),
        ("system.posix_acl_default", 3),
        ("user.", 1),
        ("trusted.", 4),
        ("security.", 6),
    ];

    static int XattrSize(IReadOnlyList<Xattr>? xattrs) => EncodeXattrs(xattrs).Length;

    /// <summary>erofs_xattr_ibody_header, then each entry (4-byte header, name suffix, value) padded to 4 bytes.</summary>
    static byte[] EncodeXattrs(IReadOnlyList<Xattr>? xattrs)
    {
        if (xattrs is null || xattrs.Count == 0)
            return [];
        using MemoryStream body = new();
        body.Write(new byte[XattrHeaderSize]); // no name filter, no shared xattrs
        Span<byte> head = stackalloc byte[4];
        foreach (Xattr x in xattrs)
        {
            (string prefix, byte index) = Array.Find(Prefixes, p =>
                x.Name.StartsWith(p.Prefix, StringComparison.Ordinal)
            );
            if (prefix is null)
                throw new ImagePipelineException(
                    $"Extended attribute '{x.Name}' has a namespace EROFS can't store."
                );
            byte[] suffix = Encoding.UTF8.GetBytes(x.Name[prefix.Length..]);
            if (suffix.Length > 255 || x.Value.Length > ushort.MaxValue)
                throw new ImagePipelineException($"Extended attribute '{x.Name}' is too large.");
            head[0] = (byte)suffix.Length;
            head[1] = index;
            BinaryPrimitives.WriteUInt16LittleEndian(head[2..], (ushort)x.Value.Length);
            body.Write(head);
            body.Write(suffix);
            body.Write(x.Value);
            body.Write(new byte[(4 - (4 + suffix.Length + x.Value.Length) % 4) % 4]);
        }
        return body.ToArray();
    }

    sealed record DirBlock(int First, int Count, int Used);

    sealed class Node(Inode meta)
    {
        public Inode Meta { get; set; } = meta;

        /// <summary>Directories only: the entries other than "." and "..".</summary>
        public List<(byte[] Name, Node Child)>? Children { get; init; }
        public List<(byte[] Name, Node Child)> Entries =>
            Children ?? throw new InvalidOperationException("Not a directory.");
        public Node? Parent { get; set; }
        public (byte[] Name, Node Child)[] Sorted { get; set; } = [];
        public List<DirBlock> DirBlocks { get; } = [];
        public bool InlineDir { get; set; }
        public int Nlink { get; set; }

        public long Size { get; set; }
        public long StartBlock { get; set; } = NullAddr;

        /// <summary>The last partial block, stored after the inode (FLAT_INLINE). null = FLAT_PLAIN.</summary>
        public byte[]? Inline { get; set; }
        public byte[] XattrBody { get; set; } = [];
        public long Nid { get; set; }
        public uint Ino { get; set; }
    }
}
