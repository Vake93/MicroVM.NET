namespace MicroVM.UnitTests.Images;

public class ErofsWriterTests
{
    /// <summary>What the flattener handed to the writer.</summary>
    sealed record Expected(Inode Meta, byte[]? Content);

    sealed class CapturingWriter : IRootfsWriter
    {
        public Dictionary<string, Expected> Items { get; } = new(StringComparer.Ordinal);

        public void AddRoot(Inode meta) => Items[""] = new(meta, null);

        public void AddDirectory(string path, Inode meta) => Items[path] = new(meta, null);

        public void AddSymlink(string path, Inode meta) => Items[path] = new(meta, null);

        public void AddSpecial(string path, Inode meta) => Items[path] = new(meta, null);

        public async Task AddFileAsync(
            string path,
            Inode meta,
            Stream content,
            CancellationToken ct
        )
        {
            using MemoryStream ms = new();
            await content.CopyToAsync(ms, ct);
            Items[path] = new(meta, ms.ToArray());
        }

        public void AddHardLink(string path, string existingPath, Inode meta) =>
            Items[path] = Items[existingPath];
    }

    static async Task<(byte[] Image, Dictionary<string, Expected> Expected)> BuildAsync(
        long inlineBudget,
        params TarFixture[] layers
    )
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        List<byte[]> tars = [.. layers.Select(l => l.Bytes())];
        Flattener flat = await Flattener.BuildAsync(
            [.. tars.Select(t => (Stream)new MemoryStream(t))],
            ct
        );
        CapturingWriter expected = new();
        await flat.WriteAsync(expected, i => new MemoryStream(tars[i]), ct);
        using MemoryStream output = new();
        ErofsWriter writer = new(output, inlineBudget: inlineBudget);
        await flat.WriteAsync(writer, i => new MemoryStream(tars[i]), ct);
        long length = await writer.FinishAsync(ct);
        Assert.Equal(output.Length, length);
        Assert.Equal(0, length % ErofsWriter.BlockSize);
        return (output.ToArray(), expected.Items);
    }

    static void AssertSame(
        Dictionary<string, Expected> expected,
        Dictionary<string, ErofsReader.Entry> image
    )
    {
        Assert.Equal(
            expected.Keys.Order(StringComparer.Ordinal),
            image.Keys.Order(StringComparer.Ordinal)
        );
        foreach ((string path, Expected want) in expected)
        {
            ErofsReader.Entry got = image[path];
            Inode m = want.Meta;
            int type = m.Kind switch
            {
                NodeKind.Directory => 0x4000,
                NodeKind.File => 0x8000,
                NodeKind.Symlink => 0xA000,
                NodeKind.CharDevice => 0x2000,
                NodeKind.BlockDevice => 0x6000,
                _ => 0x1000,
            };
            Assert.True(type == got.Type, $"{path}: type {got.Type:x}");
            Assert.True(m.Mode == got.Mode, $"{path}: mode {Convert.ToString(got.Mode, 8)}");
            Assert.Equal((uint)m.Uid, got.Uid);
            Assert.Equal((uint)m.Gid, got.Gid);
            Assert.Equal(m.MTime.ToUnixTimeSeconds(), got.MTimeSeconds);
            if (m.Kind == NodeKind.File)
            {
                Assert.True(
                    want.Content.AsSpan().SequenceEqual(got.Data),
                    $"{path}: content differs"
                );
                Assert.Equal((uint)m.LinkCount, got.Nlink);
            }
            if (m.Kind == NodeKind.Symlink)
                Assert.Equal(m.LinkTarget, got.LinkTarget);
            if (m.Kind is NodeKind.CharDevice or NodeKind.BlockDevice)
            {
                uint rdev = (uint)(
                    (m.DevMinor & 0xFF) | (m.DevMajor << 8) | ((m.DevMinor & ~0xFF) << 12)
                );
                Assert.Equal(rdev, got.Rdev);
            }
            List<(string, byte[])> wantX = [.. (m.Xattrs ?? []).Select(x => (x.Name, x.Value))];
            Assert.Equal(wantX.Count, got.Xattrs.Count);
            for (int i = 0; i < wantX.Count; i++)
            {
                Assert.Equal(wantX[i].Item1, got.Xattrs[i].Name);
                Assert.Equal(wantX[i].Item2, got.Xattrs[i].Value);
            }
        }
    }

    static byte[] Bytes(int length, int seed)
    {
        byte[] b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    static TarFixture EveryKind()
    {
        TarFixture t = new TarFixture()
            .Dir("bin/")
            .Dir("tmp/", mode: 0x3FF | 0x200) // 1777
            .Dir("home/user/", uid: 100000, gid: 100001)
            .File("bin/su", "s", mode: 0x800 | 0x1ED) // setuid 4755
            .File("empty", "")
            .File("one", "x")
            .File("home/user/owned", "mine", uid: 100000, gid: 100001)
            .Symlink("bin/sh", "busybox")
            .Symlink("long-link", new string('a', 3000))
            .HardLink("bin/su-again", "bin/su")
            .CharDevice("dev/null", 1, 3)
            .CharDevice("dev/big-minor", 10, 300)
            .Fifo("run/fifo")
            .File("unicode-файл-ü-😀", "名前");
        foreach (int size in new[] { 4095, 4096, 4097, 3 * 4096 + 5, 100_000, 2000, 3000, 3500 })
            t.File($"data/size-{size}", Bytes(size, size));
        for (int i = 0; i < 40; i++)
            t.File($"tails/f{i:D2}", Bytes(2500 + i * 37, i)); // tails that can't all share one block
        return t;
    }

    [Fact]
    public async Task EveryKindOfEntryReadsBack()
    {
        (byte[] image, Dictionary<string, Expected> expected) = await BuildAsync(
            64 << 20,
            EveryKind()
        );
        AssertSame(expected, ErofsReader.Read(image));
    }

    [Fact]
    public async Task WithoutInlineBudgetTailsGetBlocksAndReadBack()
    {
        (byte[] image, Dictionary<string, Expected> expected) = await BuildAsync(0, EveryKind());
        AssertSame(expected, ErofsReader.Read(image));
    }

    [Fact]
    public async Task LargeDirectorySpansSeveralBlocks()
    {
        TarFixture t = new();
        for (int i = 0; i < 2000; i++)
            t.File(
                $"many/{i:D4}-{new string('n', 50)}",
                i.ToString(System.Globalization.CultureInfo.InvariantCulture)
            );
        (byte[] image, Dictionary<string, Expected> expected) = await BuildAsync(64 << 20, t);
        Dictionary<string, ErofsReader.Entry> read = ErofsReader.Read(image);
        AssertSame(expected, read);
        Assert.Equal(2001, read.Keys.Count(k => k.StartsWith("many", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task XattrsKeepTheirRawBytes()
    {
        // vfs_cap_data revision 2 with cap_setuid (bit 7) and cap_net_raw (bit 13): byte 0x80 is not valid UTF-8.
        byte[] cap =
        [
            0x01,
            0x00,
            0x00,
            0x02,
            0x80,
            0x20,
            0x00,
            0x00,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
        ];
        byte[] binary = [0xFF, 0xFE, 0x00, 0x80, 0xC3];
        (byte[] image, Dictionary<string, Expected> _) = await BuildAsync(
            64 << 20,
            new TarFixture()
                .Dir("bin/")
                .FileWithXattrs(
                    "bin/ping",
                    Bytes(5000, 1),
                    ("security.capability", cap),
                    ("user.note", binary),
                    ("trusted.overlay.opaque", "y"u8.ToArray()), // dropped: overlayfs would act on it
                    ("system.nfs4_acl", [1, 2]) // dropped: no EROFS namespace
                )
        );
        ErofsReader.Entry ping = ErofsReader.Read(image)["bin/ping"];
        Assert.Equal(2, ping.Xattrs.Count);
        Assert.Equal("security.capability", ping.Xattrs[0].Name);
        Assert.Equal(cap, ping.Xattrs[0].Value);
        Assert.Equal("user.note", ping.Xattrs[1].Name);
        Assert.Equal(binary, ping.Xattrs[1].Value);
        Assert.Equal(Bytes(5000, 1), ping.Data);
    }

    [Fact]
    public async Task ALaterLayerReplacesXattrs()
    {
        (byte[] image, Dictionary<string, Expected> _) = await BuildAsync(
            64 << 20,
            new TarFixture()
                .FileWithXattrs("a", [1], ("user.x", [1]))
                .FileWithXattrs("b", [2], ("user.y", [2])),
            new TarFixture().File("a", "replaced")
        );
        Dictionary<string, ErofsReader.Entry> read = ErofsReader.Read(image);
        Assert.Empty(read["a"].Xattrs);
        Assert.Equal("user.y", Assert.Single(read["b"].Xattrs).Name);
    }

    [Fact]
    public async Task TimesBefore1970AndFractionsAreKept()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream output = new();
        ErofsWriter writer = new(output);
        DateTimeOffset t = new DateTimeOffset(1969, 12, 31, 23, 59, 59, TimeSpan.Zero).AddTicks(
            5_000_000
        );
        writer.AddRoot(
            new Inode
            {
                Kind = NodeKind.Directory,
                Mode = 0x1ED,
                Uid = 0,
                Gid = 0,
                MTime = t,
            }
        );
        Inode file = new()
        {
            Kind = NodeKind.File,
            Mode = 0x1A4,
            Uid = 0,
            Gid = 0,
            MTime = t,
            Size = 3,
            LinkCount = 1,
        };
        await writer.AddFileAsync("f", file, new MemoryStream([1, 2, 3]), ct);
        await writer.FinishAsync(ct);
        ErofsReader.Entry f = ErofsReader.Read(output.ToArray())["f"];
        Assert.Equal(-1, f.MTimeSeconds);
        Assert.Equal(500_000_000u, f.MTimeNanoseconds);
    }

    [Fact]
    public async Task TheSameInputGivesTheSameBytes()
    {
        (byte[] first, _) = await BuildAsync(64 << 20, EveryKind());
        (byte[] second, _) = await BuildAsync(64 << 20, EveryKind());
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task AFileShorterThanItsSizeFails()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using MemoryStream output = new();
        ErofsWriter writer = new(output);
        Inode file = new()
        {
            Kind = NodeKind.File,
            Mode = 0x1A4,
            Uid = 0,
            Gid = 0,
            MTime = DateTimeOffset.UnixEpoch,
            Size = 10_000,
            LinkCount = 1,
        };
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            writer.AddFileAsync("short", file, new MemoryStream(new byte[100]), ct)
        );
        Assert.Contains("ended before", e.Message);
    }
}
