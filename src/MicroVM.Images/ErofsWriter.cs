using System.Buffers.Binary;

namespace MicroVM.Images;

/// <summary>
/// Writes the flattened image as an uncompressed EROFS file system, with extended attributes (SPEC D8). The
/// format follows the kernel's <c>fs/erofs/erofs_fs.h</c> (GPL-2.0-only OR Apache-2.0) at the pinned 6.18 kernel.
/// </summary>
/// <remarks>
/// <para>
/// Layout, in 4 KiB blocks: superblock, file data in arrival order (so content streams from the layers), directory
/// blocks, then the metadata area (inodes with xattrs and inline tails), last because its size is known only at the end.
/// </para>
/// <para>
/// Every inode is the 64-byte extended form. Data is flat: the last partial block is either its own block (FLAT_PLAIN)
/// or inline after the inode (FLAT_INLINE), which must not cross a block boundary. Xattrs are all inline.
/// </para>
/// </remarks>
internal sealed class ErofsWriter : IRootfsWriter
{
    public const int BlockBits = 12;
    public const int BlockSize = 1 << BlockBits;

    private const uint Magic = 0xE0F5E1E2;
    private const int SuperOffset = 1024;
    private const int SuperSize = 128;
    private const int InodeSize = 64; // erofs_inode_extended
    private const int SlotSize = 32; // nid = offset in the metadata area / 32
    private const int DirentSize = 12;
    private const int XattrHeaderSize = 12; // erofs_xattr_ibody_header
    private const uint NullAddr = 0xFFFFFFFF;

    private const ushort LayoutFlatPlain = 0;
    private const ushort LayoutFlatInline = 2;

    /// <summary>Source of padding: every gap the writer fills is shorter than a block, but it loops if not.</summary>
    private static readonly byte[] Zeros = new byte[BlockSize];

    /// <summary>The attribute namespaces EROFS has an index for. Every name TarHeaderScan.Keep keeps needs one.</summary>
    private static readonly (string Prefix, byte Index)[] Prefixes =
    [
        ("system.posix_acl_access", 2),
        ("system.posix_acl_default", 3),
        ("user.", 1),
        ("trusted.", 4),
        ("security.", 6),
    ];
    private readonly Stream _out;

    private readonly byte[] _uuid;

    /// <summary>One buffer for every file's content, rather than one per file.</summary>
    private readonly byte[] _copyBuffer = new byte[128 << 10];
    private readonly long _inlineBudget;
    private readonly Node _root;
    private readonly Dictionary<string, Node> _dirs = new(StringComparer.Ordinal);

    /// <summary>What <see cref="AddHardLink"/> will give another name. Few files have one, so the others aren't kept.</summary>
    private readonly Dictionary<Inode, Node> _linkable = new(ReferenceEqualityComparer.Instance);

    private readonly List<Node> _nodes = [];
    private long _inlineBytes;
    private long _dataBlock = 1; // block 0 holds the superblock

    private bool _finished;

    /// <param name="output">A seekable, empty stream. The writer does not dispose it.</param>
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

    private IEnumerable<Node> Directories => _nodes.Where(n => n.Children is not null);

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
        if (!_linkable.TryGetValue(meta, out Node? existing))
            throw new ArgumentException(
                $"Hard link '{path}': '{existingPath}' has not been written.",
                nameof(meta)
            );
        (Node parent, byte[] name) = Locate(path);
        parent.Entries.Add((name, existing));
    }

    /// <summary>Writes the directories, the metadata and the superblock. Returns the image size in bytes.</summary>
    public async Task<long> FinishAsync(CancellationToken ct)
    {
        if (_finished)
            throw new InvalidOperationException("The image is already finished.");
        _finished = true;

        // Directory sizes don't depend on nids, so lay them out first.
        foreach (Node dir in Directories)
            LayOutDirectory(dir);
        PlaceDirectoryBlocks();
        long metaBlock = _dataBlock;
        long metaBlocks = AssignNids();

        // Directory contents hold nids, so they are written only now.
        await WriteDirectoryBlocksAsync(ct).ConfigureAwait(false);
        if (_out.Position != metaBlock * BlockSize)
            throw new InvalidOperationException(
                "Directory blocks did not end at the metadata area."
            );

        long end = (metaBlock + metaBlocks) * BlockSize;
        await WriteMetadataAsync(end, ct).ConfigureAwait(false);

        byte[] superblock = BuildSuperblock(metaBlock, end);
        _out.Position = SuperOffset;
        await _out.WriteAsync(superblock, ct).ConfigureAwait(false);
        await _out.FlushAsync(ct).ConfigureAwait(false);
        _out.Position = end;
        return end;
    }

    private static long Align(long value, int to) => (value + to - 1) / to * to;

    private static int Compare(byte[] a, byte[] b) => a.AsSpan().SequenceCompareTo(b);

    /// <summary>"." and ".." and the children, sorted by name bytes, packed greedily into blocks.</summary>
    private static void LayOutDirectory(Node dir)
    {
        (byte[] Name, Node Child)[] entries =
        [
            ("."u8.ToArray(), dir),
            (".."u8.ToArray(), dir.Parent ?? dir),
            .. dir.Entries,
        ];
        Array.Sort(entries, (x, y) => Compare(x.Name, y.Name));
        dir.Sorted = entries;
        dir.DirBlocks = [];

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
        dir.InlineDir = last.Used < BlockSize && FitsInline(dir, last.Used);
        dir.Nlink = 2 + dir.Entries.Count(e => e.Child.Children is not null);
    }

    private static byte[] BuildDirBlock(Node dir, DirBlock block, int size)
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
    private static byte FileType(NodeKind kind) =>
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

    private static ushort TypeBits(NodeKind kind) =>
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

    private static byte[] BuildInode(Node n)
    {
        Inode m = n.Meta;
        byte[] bytes = new byte[InodeSize];
        Span<byte> b = bytes;
        bool hasData = m.Kind is NodeKind.File or NodeKind.Directory or NodeKind.Symlink;
        ushort layout = n.Inline is not null ? LayoutFlatInline : LayoutFlatPlain;
        // erofs_inode_extended. i_format: bit 0 = extended, then the data layout.
        BinaryPrimitives.WriteUInt16LittleEndian(b[0..], (ushort)(1 | (layout << 1)));
        int xattrUnits =
            n.XattrBody.Length == 0 ? 0 : (n.XattrBody.Length - XattrHeaderSize) / 4 + 1;
        if (xattrUnits > ushort.MaxValue)
            throw new ImagePipelineException(
                $"A file has {n.XattrBody.Length} bytes of extended attributes, more than EROFS can store."
            );
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], (ushort)xattrUnits);
        BinaryPrimitives.WriteUInt16LittleEndian(
            b[4..],
            (ushort)(TypeBits(m.Kind) | (m.Mode & 0xFFF))
        );
        // b[6..8]: startblk_hi, 0
        BinaryPrimitives.WriteUInt64LittleEndian(b[8..], (ulong)(hasData ? n.Size : 0));
        // i_u: the first data block, or a device node's number.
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
        int nlink = m.Kind == NodeKind.Directory ? n.Nlink : Math.Max(1, m.LinkCount);
        BinaryPrimitives.WriteUInt32LittleEndian(b[44..], (uint)nlink);
        return bytes;
    }

    /// <summary>The kernel's new_encode_dev.</summary>
    private static uint EncodeDev(int major, int minor) =>
        (uint)((minor & 0xFF) | (major << 8) | ((minor & ~0xFF) << 12));

    /// <summary>
    /// Whether <paramref name="length"/> bytes fit in one block together with the node's inode and xattrs. The kernel
    /// requires inline data not to cross a block; AssignNids places the inode so that it doesn't.
    /// </summary>
    private static bool FitsInline(Node node, int length) =>
        InodeSize + EncodeXattrs(node.Meta.Xattrs).Length + length <= BlockSize;

    /// <summary>erofs_xattr_ibody_header, then each entry (4-byte header, name suffix, value) padded to 4 bytes.</summary>
    private static byte[] EncodeXattrs(IReadOnlyList<Xattr>? xattrs)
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

    /// <summary>Full directory blocks go after the file data.</summary>
    private void PlaceDirectoryBlocks()
    {
        foreach (Node dir in Directories)
        {
            int full = dir.DirBlocks.Count - (dir.InlineDir ? 1 : 0);
            dir.StartBlock = full > 0 ? _dataBlock : NullAddr;
            _dataBlock += full;
        }
    }

    /// <summary>
    /// Gives each inode its place in the metadata area and encodes its xattrs. Returns the area's size in blocks.
    /// </summary>
    private long AssignNids()
    {
        // nid 0 stays unused, so no inode number is 0; the root is nid 1, which also fits the superblock's 16-bit
        // root nid.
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
        return (offset + BlockSize - 1) / BlockSize;
    }

    /// <summary>Appends the full directory blocks, and keeps each inline tail for its inode.</summary>
    private async Task WriteDirectoryBlocksAsync(CancellationToken ct)
    {
        _out.Position = _out.Length;
        foreach (Node dir in Directories)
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
    }

    /// <summary>Writes each inode with its xattrs and inline tail at its nid, then pads to <paramref name="end"/>.</summary>
    private async Task WriteMetadataAsync(long end, CancellationToken ct)
    {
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
        if (_out.Position < end)
            await PadAsync(end - _out.Position, ct).ConfigureAwait(false);
    }

    private byte[] BuildSuperblock(long metaBlock, long end)
    {
        byte[] sb = new byte[SuperSize];
        Span<byte> s = sb;
        // erofs_super_block; fields not set here are 0.
        BinaryPrimitives.WriteUInt32LittleEndian(s[0..], Magic);
        s[12] = BlockBits; // blkszbits
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..], checked((ushort)_root.Nid)); // root_nid
        BinaryPrimitives.WriteUInt64LittleEndian(s[16..], (ulong)_nodes.Count); // inos
        BinaryPrimitives.WriteUInt32LittleEndian(s[36..], checked((uint)(end / BlockSize))); // blocks
        BinaryPrimitives.WriteUInt32LittleEndian(s[40..], checked((uint)metaBlock)); // meta_blkaddr
        _uuid.CopyTo(s[48..]); // uuid
        return sb;
    }

    private (Node Parent, byte[] Name) Locate(string path)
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

    private void Add(Node parent, byte[] name, Node node)
    {
        parent.Entries.Add((name, node));
        _nodes.Add(node);
        if (node.Children is null && node.Meta.LinkCount > 1)
            _linkable[node.Meta] = node;
    }

    /// <summary>Whether <paramref name="length"/> bytes can go inline after the inode. Reserves them if so.</summary>
    private bool TryInline(Node node, int length)
    {
        if (length <= 0 || !FitsInline(node, length) || _inlineBytes + length > _inlineBudget)
            return false;
        _inlineBytes += length;
        return true;
    }

    private void WriteDataBlocks(Node node, byte[] data)
    {
        long blocks = (data.Length + BlockSize - 1) / BlockSize;
        node.StartBlock = blocks > 0 ? _dataBlock : NullAddr;
        _out.Write(data);
        _out.Write(Zeros.AsSpan(0, (int)(blocks * BlockSize - data.Length)));
        _dataBlock += blocks;
    }

    private async Task PadAsync(long count, CancellationToken ct)
    {
        while (count > 0)
        {
            int n = (int)Math.Min(count, Zeros.Length);
            await _out.WriteAsync(Zeros.AsMemory(0, n), ct).ConfigureAwait(false);
            count -= n;
        }
    }

    private async Task CopyAsync(Stream content, long count, CancellationToken ct)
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

    private sealed record DirBlock(int First, int Count, int Used);

    private sealed class Node(Inode meta)
    {
        public Inode Meta { get; set; } = meta;

        /// <summary>Directories only: the entries other than "." and "..".</summary>
        public List<(byte[] Name, Node Child)>? Children { get; init; }
        public List<(byte[] Name, Node Child)> Entries =>
            Children ?? throw new InvalidOperationException("Not a directory.");
        public Node? Parent { get; set; }
        public (byte[] Name, Node Child)[] Sorted { get; set; } = [];

        /// <summary>Set for directories once they are laid out.</summary>
        public IList<DirBlock> DirBlocks { get; set; } = Array.Empty<DirBlock>();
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
