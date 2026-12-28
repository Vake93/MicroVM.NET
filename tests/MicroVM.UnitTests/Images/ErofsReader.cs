using System.Buffers.Binary;

namespace MicroVM.UnitTests.Images;

/// <summary>
/// Reads an EROFS image back, independently of <see cref="ErofsWriter"/>, and checks the rules the kernel enforces:
/// inline data within one block, sorted directory entries, "." and ".." pointing where they should.
/// </summary>
internal static class ErofsReader
{
    public sealed record Entry(
        string Path,
        int Type,
        int Mode,
        uint Uid,
        uint Gid,
        long MTimeSeconds,
        uint MTimeNanoseconds,
        uint Nlink,
        ulong Nid,
        byte[]? Data,
        uint Rdev,
        List<(string Name, byte[] Value)> Xattrs
    )
    {
        public string? LinkTarget =>
            Type == 0xA000 && Data is { } d ? Encoding.UTF8.GetString(d) : null;
    }

    private sealed record RawInode(
        int Type,
        int Mode,
        long Size,
        uint IU,
        uint Uid,
        uint Gid,
        long MTime,
        uint Nsec,
        uint Nlink,
        int Layout,
        long Offset,
        int XattrSize
    );

    public static Dictionary<string, Entry> Read(byte[] img)
    {
        ReadOnlySpan<byte> sb = img.AsSpan(1024, 128);
        Assert.Equal(0xE0F5E1E2u, BinaryPrimitives.ReadUInt32LittleEndian(sb));
        int blkBits = sb[12];
        Assert.Equal(12, blkBits);
        int bs = 1 << blkBits;
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(sb[80..])); // no incompatible features
        Assert.Equal(0, sb[90]); // dirblkbits
        ulong rootNid = BinaryPrimitives.ReadUInt16LittleEndian(sb[14..]);
        long blocks = BinaryPrimitives.ReadUInt32LittleEndian(sb[36..]);
        long meta = BinaryPrimitives.ReadUInt32LittleEndian(sb[40..]);
        ulong inos = BinaryPrimitives.ReadUInt64LittleEndian(sb[16..]);
        Assert.Equal(img.LongLength, blocks * bs);

        Dictionary<string, Entry> result = new(StringComparer.Ordinal);
        HashSet<ulong> seen = [];
        Walk("", rootNid, rootNid);
        Assert.Equal(inos, (ulong)seen.Count);
        return result;

        void Walk(string path, ulong nid, ulong parentNid)
        {
            RawInode ino = ReadInode(nid);
            seen.Add(nid);
            byte[] data = ReadData(ino, nid);
            result[path] = new Entry(
                path,
                ino.Type,
                ino.Mode,
                ino.Uid,
                ino.Gid,
                ino.MTime,
                ino.Nsec,
                ino.Nlink,
                nid,
                ino.Type is 0x8000 or 0xA000 ? data : null,
                ino.Type is 0x2000 or 0x6000 ? ino.IU : 0,
                ReadXattrs(ino)
            );
            if (ino.Type != 0x4000)
                return;

            List<(byte[] Name, ulong Nid, int FileType)> entries = ReadDir(data, bs);
            for (int i = 1; i < entries.Count; i++)
                Assert.True(
                    entries[i - 1].Name.AsSpan().SequenceCompareTo(entries[i].Name) < 0,
                    $"'{path}': entries out of order"
                );
            Assert.Equal(nid, entries.Single(e => e.Name.AsSpan().SequenceEqual("."u8)).Nid);
            Assert.Equal(parentNid, entries.Single(e => e.Name.AsSpan().SequenceEqual(".."u8)).Nid);
            int subdirs = 0;
            foreach ((byte[] name, ulong child, int fileType) in entries)
            {
                string n = Encoding.UTF8.GetString(name);
                if (n is "." or "..")
                    continue;
                string childPath = path.Length == 0 ? n : path + "/" + n;
                RawInode c = ReadInode(child);
                Assert.Equal(FileType(c.Type), fileType);
                if (c.Type == 0x4000)
                {
                    subdirs++;
                    Walk(childPath, child, nid);
                }
                else if (!seen.Contains(child))
                    Walk(childPath, child, nid);
                else
                    result[childPath] = result.Values.First(e => e.Nid == child) with
                    {
                        Path = childPath,
                    };
            }
            Assert.Equal((uint)(2 + subdirs), ino.Nlink);
        }

        RawInode ReadInode(ulong nid)
        {
            long off = meta * bs + (long)nid * 32;
            ReadOnlySpan<byte> b = img.AsSpan((int)off, 64);
            ushort format = BinaryPrimitives.ReadUInt16LittleEndian(b);
            Assert.Equal(1, format & 1); // extended
            int layout = (format >> 1) & 7;
            Assert.True(layout is 0 or 2, $"nid {nid}: layout {layout}");
            ushort icount = BinaryPrimitives.ReadUInt16LittleEndian(b[2..]);
            ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(b[4..]);
            return new RawInode(
                mode & 0xF000,
                mode & 0xFFF,
                BinaryPrimitives.ReadInt64LittleEndian(b[8..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[16..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[24..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[28..]),
                BinaryPrimitives.ReadInt64LittleEndian(b[32..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[40..]),
                BinaryPrimitives.ReadUInt32LittleEndian(b[44..]),
                layout,
                off,
                icount == 0 ? 0 : 12 + 4 * (icount - 1)
            );
        }

        byte[] ReadData(RawInode ino, ulong nid)
        {
            if (ino.Type is not (0x8000 or 0x4000 or 0xA000))
            {
                Assert.Equal(0, ino.Size);
                return [];
            }
            byte[] data = new byte[ino.Size];
            long nblocks = (ino.Size + bs - 1) / bs;
            long fromBlocks = ino.Layout == 2 ? (nblocks - 1) * bs : ino.Size;
            if (fromBlocks > 0)
            {
                Assert.NotEqual(0xFFFFFFFFu, ino.IU);
                Assert.True(
                    (ino.IU + (fromBlocks + bs - 1) / bs) * bs <= meta * bs,
                    $"nid {nid}: data in metadata"
                );
                Array.Copy(img, (long)ino.IU * bs, data, 0, fromBlocks);
            }
            if (ino.Layout == 2)
            {
                long at = ino.Offset + 64 + ino.XattrSize;
                long tail = ino.Size - fromBlocks;
                Assert.True(tail > 0, $"nid {nid}: inline layout without a tail");
                Assert.True(
                    at % bs + tail <= bs,
                    $"nid {nid}: inline data crosses a block boundary"
                );
                Array.Copy(img, at, data, fromBlocks, tail);
            }
            return data;
        }

        List<(string, byte[])> ReadXattrs(RawInode ino)
        {
            List<(string, byte[])> list = [];
            if (ino.XattrSize == 0)
                return list;
            Assert.True(ino.XattrSize > 12, "an xattr header with no entries");
            long at = ino.Offset + 64;
            Assert.Equal(0, img[at + 4]); // no shared xattrs
            long pos = at + 12;
            long end = at + ino.XattrSize;
            while (pos < end)
            {
                int nameLen = img[pos];
                int index = img[pos + 1];
                int valueLen = BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan((int)pos + 2));
                string prefix = index switch
                {
                    1 => "user.",
                    2 => "system.posix_acl_access",
                    3 => "system.posix_acl_default",
                    4 => "trusted.",
                    6 => "security.",
                    _ => throw new InvalidDataException($"xattr index {index}"),
                };
                string name = prefix + Encoding.UTF8.GetString(img, (int)pos + 4, nameLen);
                byte[] value = img.AsSpan((int)pos + 4 + nameLen, valueLen).ToArray();
                list.Add((name, value));
                pos += (4 + nameLen + valueLen + 3) / 4 * 4;
            }
            Assert.Equal(end, pos);
            return list;
        }
    }

    private static List<(byte[] Name, ulong Nid, int FileType)> ReadDir(byte[] data, int bs)
    {
        List<(byte[], ulong, int)> list = [];
        for (int start = 0; start < data.Length; start += bs)
        {
            int max = Math.Min(bs, data.Length - start);
            ReadOnlySpan<byte> blk = data.AsSpan(start, max);
            int nameoff0 = BinaryPrimitives.ReadUInt16LittleEndian(blk[8..]);
            Assert.True(nameoff0 >= 12 && nameoff0 % 12 == 0 && nameoff0 < max, "bad nameoff0");
            int count = nameoff0 / 12;
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> d = blk.Slice(i * 12, 12);
                int nameoff = BinaryPrimitives.ReadUInt16LittleEndian(d[8..]);
                int len;
                if (i + 1 < count)
                    len =
                        BinaryPrimitives.ReadUInt16LittleEndian(blk[((i + 1) * 12 + 8)..])
                        - nameoff;
                else
                {
                    ReadOnlySpan<byte> rest = blk[nameoff..];
                    int nul = rest.IndexOf((byte)0);
                    len = nul < 0 ? rest.Length : nul;
                }
                Assert.True(len is > 0 and <= 255 && nameoff + len <= max, "bad dirent");
                list.Add(
                    (
                        blk.Slice(nameoff, len).ToArray(),
                        BinaryPrimitives.ReadUInt64LittleEndian(d),
                        d[10]
                    )
                );
            }
        }
        return list;
    }

    private static int FileType(int type) =>
        type switch
        {
            0x8000 => 1,
            0x4000 => 2,
            0x2000 => 3,
            0x6000 => 4,
            0x1000 => 5,
            0xA000 => 7,
            _ => 0,
        };
}
