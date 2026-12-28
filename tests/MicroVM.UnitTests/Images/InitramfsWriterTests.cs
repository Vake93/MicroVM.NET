using MicroVM.Debug;

namespace MicroVM.UnitTests.Images;

public class InitramfsWriterTests
{
    private static async Task<List<CpioReader.Entry>> BuildAsync(
        byte[] init,
        params TarFixture[] layers
    )
    {
        List<byte[]> tars = [.. layers.Select(l => l.Bytes())];
        Flattener flat = await Flattener.BuildAsync(
            [.. tars.Select(t => (Stream)new MemoryStream(t))],
            new ImageLimits(),
            TestContext.Current.CancellationToken
        );
        using MemoryStream output = new();
        CpioWriter cpio = new(output);
        await AgentArchive.WriteAsync(
            cpio,
            new MemoryStream(init),
            init.Length,
            imageFollows: true,
            TestContext.Current.CancellationToken
        );
        await flat.WriteAsync(
            new InitramfsWriter(cpio),
            i => new MemoryStream(tars[i]),
            TestContext.Current.CancellationToken
        );
        cpio.WriteTrailer();
        Assert.Equal(0, output.Length % 512);
        return CpioReader.Read(output.ToArray());
    }

    [Fact]
    public async Task BaseArchiveComesFirstWithInitAndConsole()
    {
        List<CpioReader.Entry> entries = await BuildAsync(
            [1, 2, 3],
            new TarFixture().File("etc/hostname", "x")
        );
        CpioReader.Entry init = entries.Single(e => e.Name == "init");
        Assert.Equal(new byte[] { 1, 2, 3 }, init.Data);
        Assert.Equal(0x8000u | 0x1ED, init.Mode);
        CpioReader.Entry console = entries.Single(e => e.Name == "dev/console");
        Assert.Equal(0x2000u, console.Type);
        Assert.Equal((5u, 1u), (console.RdevMajor, console.RdevMinor));
        // The .NET runtime needs /dev/urandom before the agent mounts devtmpfs.
        CpioReader.Entry urandom = entries.Single(e => e.Name == "dev/urandom");
        Assert.Equal(0x2000u, urandom.Type);
        Assert.Equal((1u, 9u), (urandom.RdevMajor, urandom.RdevMinor));
        Assert.Contains(entries, e => e.Name == "dev/null" && e.RdevMinor == 3);
        Assert.True(
            entries.FindIndex(e => e.Name == "init")
                < entries.FindIndex(e => e.Name == "rootfs/etc/hostname")
        );
    }

    [Fact]
    public async Task ImageEntriesAreUnderRootfsWithMetadata()
    {
        List<CpioReader.Entry> entries = await BuildAsync(
            [0],
            new TarFixture()
                .Dir("bin/")
                .File("bin/su", "s", mode: 0x800 | 0x1ED, uid: 0, gid: 0)
                .File("home/u/f", "data", mode: 0x180, uid: 1000, gid: 1000)
                .Symlink("bin/sh", "busybox")
                .CharDevice("dev/null", 1, 3)
        );
        CpioReader.Entry su = entries.Single(e => e.Name == "rootfs/bin/su");
        Assert.Equal(0x800u | 0x1ED, su.Perm);
        CpioReader.Entry f = entries.Single(e => e.Name == "rootfs/home/u/f");
        Assert.Equal("data", f.Text);
        Assert.Equal((1000u, 1000u, 0x180u), (f.Uid, f.Gid, f.Perm));
        CpioReader.Entry sh = entries.Single(e => e.Name == "rootfs/bin/sh");
        Assert.Equal(0xA000u, sh.Type);
        Assert.Equal("busybox", sh.Text);
        CpioReader.Entry dn = entries.Single(e => e.Name == "rootfs/dev/null");
        Assert.Equal((0x2000u, 1u, 3u), (dn.Type, dn.RdevMajor, dn.RdevMinor));
        // Once only, from the image's root: a second entry would replace the image root's mtime.
        Assert.Equal(0x4000u, entries.Single(e => e.Name == "rootfs").Type);
        Assert.True(f.MTime > 1_700_000_000);
    }

    [Fact]
    public async Task HardLinksShareInodeAndOnlyFirstCarriesData()
    {
        List<CpioReader.Entry> entries = await BuildAsync(
            [0],
            new TarFixture().File("a", "payload").HardLink("b", "a").HardLink("c", "a")
        );
        List<CpioReader.Entry> names =
        [
            .. entries.Where(e => e.Name is "rootfs/a" or "rootfs/b" or "rootfs/c"),
        ];
        Assert.Equal(3, names.Count);
        Assert.Single(names.Select(e => e.Ino).Distinct());
        Assert.All(names, e => Assert.Equal(3u, e.Nlink));
        Assert.Equal("payload", names[0].Text);
        Assert.All(names.Skip(1), e => Assert.Empty(e.Data));
    }

    /// <summary>The kernel links special files as it does regular ones, but makes every symlink anew.</summary>
    [Fact]
    public async Task HardLinksToSpecialFilesShareAnInodeAndSymlinksAreCopied()
    {
        List<CpioReader.Entry> entries = await BuildAsync(
            [0],
            new TarFixture()
                .CharDevice("null", 1, 3)
                .HardLink("null2", "null")
                .Symlink("s", "target")
                .HardLink("s2", "s")
        );
        CpioReader.Entry[] devices =
        [
            .. entries.Where(e => e.Name is "rootfs/null" or "rootfs/null2"),
        ];
        Assert.Equal(2, devices.Length);
        Assert.Single(devices.Select(e => e.Ino).Distinct());
        Assert.All(devices, e =>
            Assert.Equal((0x2000u, 2u, 1u, 3u), (e.Type, e.Nlink, e.RdevMajor, e.RdevMinor))
        );
        CpioReader.Entry[] symlinks = [.. entries.Where(e => e.Name is "rootfs/s" or "rootfs/s2")];
        Assert.Equal(2, symlinks.Length);
        Assert.All(symlinks, e => Assert.Equal((0xA000u, 1u, "target"), (e.Type, e.Nlink, e.Text)));
    }

    [Fact]
    public async Task UniqueInodesForDistinctFiles()
    {
        List<CpioReader.Entry> entries = await BuildAsync(
            [0],
            new TarFixture().File("a", "1").File("b", "2").Dir("d/")
        );
        Assert.Equal(entries.Count, entries.Select(e => e.Ino).Distinct().Count());
    }

    [Fact]
    public void FilesOver4GiBAreRejected()
    {
        CpioWriter cpio = new(Stream.Null);
        ImagePipelineException e = Assert.Throws<ImagePipelineException>(() =>
            cpio.WriteHeader("big", 0x81A4, 0, 0, 1, 0, 5L << 30, 1)
        );
        Assert.Contains("4 GiB", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TimesAreClampedTo32Bits()
    {
        Assert.Equal(0u, CpioWriter.Time(new DateTimeOffset(1960, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(
            uint.MaxValue,
            CpioWriter.Time(new DateTimeOffset(2200, 1, 1, 0, 0, 0, TimeSpan.Zero))
        );
    }
}
