using System.Buffers.Binary;

namespace MicroVM.Images;

/// <summary>
/// Makes an empty ext4 file system without a journal in a file that reads as zeros, such as a new sparse file. The
/// format is described in the kernel's <c>Documentation/filesystems/ext4</c>.
/// </summary>
/// <remarks>
/// Every block group holds its own bitmaps and inode table. Only the first group's are written, and the block bitmap of
/// the last: ext4 wants that one to be there. The others are marked uninitialized, and the kernel fills them in when it
/// first uses the group. So a disk of any size needs three writes. There are no backup superblocks.
/// </remarks>
internal static class Ext4Formatter
{
    public const long MinSize = 64L << 20;

    /// <summary>8 TiB. The format goes to 16, but files on NTFS and ext4 stop a little short of that.</summary>
    public const long MaxSize = 8L << 40;

    private const int BlockSize = 4096;
    private const int BlocksPerGroup = 8 * BlockSize; // one bitmap block
    private const int InodeSize = 256;
    private const int InodesPerGroup = BlocksPerGroup / 4; // one per 16 KiB, the usual ratio
    private const int InodeTableBlocks = InodesPerGroup * InodeSize / BlockSize;

    /// <summary>Two bitmaps and the inode table.</summary>
    private const int GroupOverhead = 2 + InodeTableBlocks;
    private const int DescriptorSize = 32;

    private const int SuperOffset = 1024;
    private const uint RootInode = 2;
    private const uint LostAndFoundInode = 11; // the first that isn't reserved
    private const int Directories = 2; // the root and lost+found, of one block each
    private const ushort ExtraInodeSize = 32;

    private const ushort InodesUninitialized = 1;
    private const ushort BlocksUninitialized = 2;
    private const ushort InodeTableZeroed = 4; // saves the kernel from writing zeros over the whole table

    /// <summary>What to write, and where, to turn <paramref name="size"/> zeros into an empty file system.</summary>
    /// <param name="size">From <see cref="MinSize"/> to <see cref="MaxSize"/>.</param>
    /// <param name="uuid">16 bytes.</param>
    public static IReadOnlyList<(long Offset, byte[] Data)> Build(
        long size,
        byte[] uuid,
        DateTimeOffset now
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, MinSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, MaxSize);
        if (uuid.Length != 16)
            throw new ArgumentException("A UUID has 16 bytes.", nameof(uuid));

        Layout layout = new(size);
        List<(long, byte[])> writes =
        [
            (0, BuildHead(layout, uuid, now)),
            (layout.FirstDirectoryBlock * BlockSize, BuildDirectories()),
        ];
        int last = layout.Groups - 1;
        if (last > 0)
        {
            byte[] bitmap = new byte[BlockSize];
            SetBits(bitmap, 0, GroupOverhead);
            SetBits(bitmap, layout.BlocksIn(last), BlocksPerGroup); // past the end of the disk
            writes.Add((layout.BitmapBlock(last) * BlockSize, bitmap));
        }
        return writes;
    }

    /// <summary>From the superblock to the first block of the inode table, which is as far as group 0's inodes go.</summary>
    private static byte[] BuildHead(Layout layout, byte[] uuid, DateTimeOffset now)
    {
        byte[] head = new byte[(1 + layout.DescriptorBlocks + 3) * BlockSize];
        uint time = (uint)now.ToUnixTimeSeconds();
        WriteSuperblock(head.AsSpan(SuperOffset), layout, uuid, time);
        ushort uuidCrc = Crc16(0xFFFF, uuid);

        for (int group = 0; group < layout.Groups; group++)
            WriteDescriptor(
                head.AsSpan(BlockSize + group * DescriptorSize, DescriptorSize),
                layout,
                group,
                uuidCrc
            );

        int bitmaps = (1 + layout.DescriptorBlocks) * BlockSize;
        Span<byte> blockBitmap = head.AsSpan(bitmaps, BlockSize);
        SetBits(blockBitmap, 0, layout.UsedInGroup0);
        SetBits(blockBitmap, layout.BlocksIn(0), BlocksPerGroup); // past the end of a small disk
        Span<byte> inodeBitmap = head.AsSpan(bitmaps + BlockSize, BlockSize);
        SetBits(inodeBitmap, 0, (int)LostAndFoundInode);
        SetBits(inodeBitmap, InodesPerGroup, BlocksPerGroup);

        Span<byte> inodes = head.AsSpan(bitmaps + 2 * BlockSize, BlockSize);
        uint block = (uint)layout.FirstDirectoryBlock;
        // Links: a directory's name and its ".", and for the root lost+found's "..".
        WriteDirectoryInode(
            InodeAt(inodes, RootInode),
            mode: 0x1ED /* 0755 */
            ,
            links: 3,
            block,
            time
        );
        WriteDirectoryInode(
            InodeAt(inodes, LostAndFoundInode),
            mode: 0x1C0, // 0700
            links: 2,
            block + 1,
            time
        );
        return head;
    }

    private static Span<byte> InodeAt(Span<byte> table, uint inode) =>
        table.Slice((int)(inode - 1) * InodeSize, InodeSize);

    private static void SetBits(Span<byte> bitmap, int from, int to)
    {
        for (int bit = from; bit < to; bit++)
            bitmap[bit / 8] |= (byte)(1 << (bit % 8));
    }

    private static void WriteSuperblock(Span<byte> s, Layout layout, byte[] uuid, uint time)
    {
        U32(s, 0x00, layout.Inodes);
        U32(s, 0x04, (uint)layout.Blocks);
        U32(s, 0x0C, (uint)layout.FreeBlocks);
        U32(s, 0x10, layout.Inodes - LostAndFoundInode);
        U32(s, 0x18, 2); // block size: 1024 << 2
        U32(s, 0x1C, 2); // cluster size, the same
        U32(s, 0x20, BlocksPerGroup);
        U32(s, 0x24, BlocksPerGroup); // clusters
        U32(s, 0x28, InodesPerGroup);
        U32(s, 0x30, time); // last write
        U16(s, 0x36, 0xFFFF); // no check after a number of mounts
        U16(s, 0x38, 0xEF53); // magic
        U16(s, 0x3A, 1); // cleanly unmounted
        U16(s, 0x3C, 2); // on errors: go read-only, so that programs notice
        U32(s, 0x40, time); // last check
        U32(s, 0x4C, 1); // revision with the fields below
        U32(s, 0x54, LostAndFoundInode); // first inode that isn't reserved
        U16(s, 0x58, InodeSize);
        U32(s, 0x5C, 0x8 | 0x20 | 0x200); // compatible: ext_attr, dir_index, sparse_super2 (no backups listed)
        U32(s, 0x60, 0x2 | 0x40); // incompatible: filetype, extents
        // Read-only compatible: large_file, huge_file, gdt_csum (uninitialized groups), dir_nlink, extra_isize
        U32(s, 0x64, 0x2 | 0x8 | 0x10 | 0x20 | 0x40);
        uuid.CopyTo(s[0x68..]);
        uuid.CopyTo(s[0xEC..]); // seed of the directory hash
        s[0xFC] = 1; // directory hash: half MD4
        U32(s, 0x100, 0x4 | 0x8); // default mount options: user_xattr, acl
        U32(s, 0x108, time); // created
        U16(s, 0x15C, ExtraInodeSize); // minimum
        U16(s, 0x15E, ExtraInodeSize); // wanted
        U32(s, 0x160, 1); // the directory hash takes characters as signed
    }

    private static void WriteDescriptor(Span<byte> d, Layout layout, int group, ushort uuidCrc)
    {
        bool first = group == 0;
        uint bitmap = (uint)layout.BitmapBlock(group);
        int usedBlocks = first ? layout.UsedInGroup0 : GroupOverhead;
        ushort freeInodes = (ushort)(InodesPerGroup - (first ? (int)LostAndFoundInode : 0));
        U32(d, 0x00, bitmap);
        U32(d, 0x04, bitmap + 1); // inode bitmap
        U32(d, 0x08, bitmap + 2); // inode table
        U16(d, 0x0C, (ushort)(layout.BlocksIn(group) - usedBlocks));
        U16(d, 0x0E, freeInodes);
        U16(d, 0x10, (ushort)(first ? Directories : 0));
        int flags = InodeTableZeroed;
        if (!first)
            flags |= InodesUninitialized;
        if (!first && group != layout.Groups - 1)
            flags |= BlocksUninitialized;
        U16(d, 0x12, (ushort)flags);
        U16(d, 0x1C, freeInodes); // never used, at the end of the table
        Span<byte> number = stackalloc byte[4];
        U32(number, 0, (uint)group);
        U16(d, 0x1E, Crc16(Crc16(uuidCrc, number), d[..0x1E]));
    }

    private static void WriteDirectoryInode(
        Span<byte> inode,
        ushort mode,
        ushort links,
        uint block,
        uint time
    )
    {
        U16(inode, 0x00, (ushort)(0x4000 | mode)); // S_IFDIR
        U32(inode, 0x04, BlockSize); // size
        U32(inode, 0x08, time); // atime, ctime, mtime
        U32(inode, 0x0C, time);
        U32(inode, 0x10, time);
        U16(inode, 0x1A, links);
        U32(inode, 0x1C, BlockSize / 512);
        U32(inode, 0x20, 0x80000); // has extents
        Span<byte> extents = inode[0x28..];
        U16(extents, 0, 0xF30A); // magic
        U16(extents, 2, 1); // extents used
        U16(extents, 4, 4); // of
        U16(extents, 16, 1); // the extent: one block, from file block 0
        U32(extents, 20, block);
        U16(inode, 0x80, ExtraInodeSize);
        U32(inode, 0x90, time); // creation
    }

    private static byte[] BuildDirectories()
    {
        byte[] blocks = new byte[Directories * BlockSize];
        Span<byte> root = blocks.AsSpan(0, BlockSize);
        WriteEntry(root, RootInode, 12, "."u8);
        WriteEntry(root[12..], RootInode, 12, ".."u8);
        WriteEntry(root[24..], LostAndFoundInode, BlockSize - 24, "lost+found"u8);
        Span<byte> lostAndFound = blocks.AsSpan(BlockSize);
        WriteEntry(lostAndFound, LostAndFoundInode, 12, "."u8);
        WriteEntry(lostAndFound[12..], RootInode, BlockSize - 12, ".."u8);
        return blocks;
    }

    private static void WriteEntry(
        Span<byte> entry,
        uint inode,
        int length,
        ReadOnlySpan<byte> name
    )
    {
        U32(entry, 0, inode);
        U16(entry, 4, (ushort)length);
        entry[6] = (byte)name.Length;
        entry[7] = 2; // a directory
        name.CopyTo(entry[8..]);
    }

    /// <summary>CRC-16 with polynomial 0x8005, bits reversed, as the kernel's crc16().</summary>
    private static ushort Crc16(ushort crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }

    private static void U16(Span<byte> s, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(s[offset..], value);

    private static void U32(Span<byte> s, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(s[offset..], value);

    /// <summary>
    /// Group 0 is: superblock, group descriptors, block bitmap, inode bitmap, inode table, then the two directories.
    /// The other groups begin with their block bitmap.
    /// </summary>
    private readonly struct Layout
    {
        public Layout(long size)
        {
            long blocks = size / BlockSize;
            // A last group with hardly more room than its own tables isn't worth having.
            long rest = blocks % BlocksPerGroup;
            if (rest < 2 * GroupOverhead)
                blocks -= rest;
            Blocks = blocks;
            Groups = (int)((blocks + BlocksPerGroup - 1) / BlocksPerGroup);
            DescriptorBlocks = (Groups * DescriptorSize + BlockSize - 1) / BlockSize;
        }

        public long Blocks { get; }
        public int Groups { get; }
        public int DescriptorBlocks { get; }

        public long FirstDirectoryBlock => 1 + DescriptorBlocks + GroupOverhead;
        public int UsedInGroup0 => (int)FirstDirectoryBlock + Directories;

        public long FreeBlocks => Blocks - UsedInGroup0 - (long)(Groups - 1) * GroupOverhead;

        public uint Inodes => (uint)Groups * InodesPerGroup;

        public long BitmapBlock(int group) =>
            group == 0 ? 1 + DescriptorBlocks : (long)group * BlocksPerGroup;

        public int BlocksIn(int group) =>
            (int)Math.Min(BlocksPerGroup, Blocks - (long)group * BlocksPerGroup);
    }
}
