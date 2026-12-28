namespace MicroVM.UnitTests.Images;

public class FlattenerTests
{
    [Fact]
    public async Task LaterLayerReplacesFileContent()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().Dir("etc/").File("etc/a", "one"),
            new TarFixture().Dir("etc/").File("etc/a", "two")
        );
        Assert.Equal("two", w["etc/a"].Content);
    }

    [Fact]
    public async Task WhiteoutDeletesLowerEntryAndIsNotWritten()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().Dir("etc/").File("etc/a", "1").File("etc/b", "2"),
            new TarFixture().Dir("etc/").Whiteout("etc/a")
        );
        Assert.False(w.Has("etc/a"));
        Assert.True(w.Has("etc/b"));
        Assert.DoesNotContain(w.Items, i => i.Path.Contains(".wh.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhiteoutOfDirectoryRemovesSubtree()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().Dir("d/").Dir("d/sub/").File("d/sub/f", "x"),
            new TarFixture().Whiteout("d")
        );
        Assert.DoesNotContain(w.Items, i => i.Path.StartsWith("d", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhiteoutDoesNotRemoveSameLayerEntry()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().File("a", "lower"),
            new TarFixture().File("a", "upper").Whiteout("a")
        );
        Assert.Equal("upper", w["a"].Content);
    }

    /// <summary>A layer that deletes a directory and makes it again: only the new content stays.</summary>
    [Theory]
    [InlineData(".wh.d", "d/", "d/new")]
    [InlineData("d/", ".wh.d", "d/new")]
    [InlineData("d/", "d/new", ".wh.d")]
    [InlineData(".wh.d", "d/new")]
    [InlineData("d/new", ".wh.d")]
    public async Task WhiteoutOfADirectoryMadeAgainWorksInAnyOrder(params string[] upperEntries)
    {
        TarFixture lower = new TarFixture()
            .Dir("d/")
            .File("d/old", "lower")
            .File("d/sub/old", "lower")
            .File("kept", "lower");
        TarFixture upper = new();
        foreach (string entry in upperEntries)
            _ = entry switch
            {
                ".wh.d" => upper.Whiteout("d"),
                "d/" => upper.Dir(entry),
                _ => upper.File(entry, "upper"),
            };
        RecordingWriter w = await RecordingWriter.FlattenAsync(lower, upper);
        Assert.Equal(
            ["", "d", "d/new", "kept"], // "" is the root
            w.Items.Select(i => i.Path).Order(StringComparer.Ordinal)
        );
    }

    [Fact]
    public async Task OpaqueDirectoryHidesLowerChildrenOnly()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().Dir("d/").File("d/old", "x").Dir("d/olddir/").File("d/olddir/f", "y"),
            new TarFixture().Dir("d/").File("d/new", "n").Opaque("d")
        );
        Assert.True(w.Has("d"));
        Assert.True(w.Has("d/new"));
        Assert.False(w.Has("d/old"));
        Assert.False(w.Has("d/olddir"));
        Assert.False(w.Has("d/olddir/f"));
    }

    [Fact]
    public async Task OpaqueMarkerBeforeSameLayerChildrenKeepsThem()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().Dir("d/").File("d/old", "x"),
            new TarFixture().Dir("d/").Opaque("d").File("d/new", "n")
        );
        Assert.True(w.Has("d/new"));
        Assert.False(w.Has("d/old"));
    }

    [Fact]
    public async Task FileReplacesDirectoryAndItsSubtree()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().Dir("x/").File("x/inner", "i"),
            new TarFixture().File("x", "now a file")
        );
        Assert.Equal("file", w["x"].Op);
        Assert.False(w.Has("x/inner"));
    }

    [Fact]
    public async Task DirectoryReplacesSymlinkWithoutFollowingIt()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture()
                .Dir("usr/")
                .Dir("usr/lib/")
                .File("usr/lib/keep", "k")
                .Symlink("lib", "usr/lib"),
            new TarFixture().File("lib/new", "n")
        );
        Assert.Equal("dir", w["lib"].Op); // implicit parent replaced the symlink
        Assert.True(w.Has("lib/new"));
        Assert.True(w.Has("usr/lib/keep"));
        Assert.False(w.Has("usr/lib/new")); // the symlink was not followed
    }

    [Fact]
    public async Task ExplicitDirectoryUpdatesMetadataAndKeepsChildren()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().Dir("d/", 0x1ED).File("d/f", "x"),
            new TarFixture().Dir("d/", 0x1C0, 5, 6)
        );
        Assert.Equal(0x1C0, w["d"].Meta.Mode);
        Assert.Equal(5, w["d"].Meta.Uid);
        Assert.Equal(6, w["d"].Meta.Gid);
        Assert.True(w.Has("d/f"));
    }

    [Fact]
    public async Task PreservesModeOwnerSpecialBitsAndMtime()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture()
                .Dir("bin/")
                .File("bin/su", "s", mode: 0x800 | 0x1ED, uid: 0, gid: 0)
                .File("bin/sg", "g", mode: 0x400 | 0x1ED, uid: 1000, gid: 50)
                .Dir("tmp/", 0x200 | 0x1FF)
        );
        Assert.Equal(0x800 | 0x1ED, w["bin/su"].Meta.Mode);
        Assert.Equal(0x400 | 0x1ED, w["bin/sg"].Meta.Mode);
        Assert.Equal(1000, w["bin/sg"].Meta.Uid);
        Assert.Equal(50, w["bin/sg"].Meta.Gid);
        Assert.Equal(0x200 | 0x1FF, w["tmp"].Meta.Mode);
        Assert.Equal(
            new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero),
            w["bin/su"].Meta.MTime
        );
    }

    [Fact]
    public async Task ImplicitParentsGet0755Root()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().File("a/b/c", "x", uid: 7)
        );
        Assert.Equal(0x1ED, w["a"].Meta.Mode);
        Assert.Equal(0, w["a/b"].Meta.Uid);
        Assert.Equal(0, w["a/b"].Meta.Gid);
    }

    [Fact]
    public async Task HardLinksShareContentAndAreWrittenAfterTheFirstName()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture()
                .Dir("bin/")
                .File("bin/busybox", "BB", mode: 0x1ED)
                .HardLink("bin/sh", "bin/busybox")
        );
        RecordingWriter.Entry file = w.Items.Single(i => i.Op == "file");
        RecordingWriter.Entry link = w.Items.Single(i => i.Op == "hardlink");
        Assert.Equal("BB", file.Content);
        Assert.Equal(file.Path, link.LinkTo);
        Assert.Equal(2, file.Meta.LinkCount);
        Assert.True(w.Items.IndexOf(file) < w.Items.IndexOf(link));
    }

    [Fact]
    public async Task HardLinksToSymlinksAndSpecialFilesAreKept()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture()
                .Symlink("a", "target")
                .HardLink("b", "a")
                .Fifo("p")
                .HardLink("q", "p")
                .CharDevice("x", 1, 3)
                .HardLink("y", "x"),
            new TarFixture().Whiteout("x")
        );
        Assert.Equal(("symlink", 2), (w["a"].Op, w["a"].Meta.LinkCount));
        Assert.Equal(("hardlink", "a"), (w["b"].Op, w["b"].LinkTo));
        Assert.Equal(("special", 2), (w["p"].Op, w["p"].Meta.LinkCount));
        Assert.Equal(("hardlink", "p"), (w["q"].Op, w["q"].LinkTo));
        // Its first name is gone.
        Assert.Equal(("special", 1), (w["y"].Op, w["y"].Meta.LinkCount));
    }

    /// <summary>Pass 2 opens only the layers that hold content.</summary>
    [Fact]
    public async Task LayersWithoutContentAreNotReadAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[][] tars =
        [
            new TarFixture().File("gone", "1").Bytes(),
            new TarFixture().File("a", "2").Bytes(),
            new TarFixture().Whiteout("gone").Symlink("s", "a").Bytes(),
            new TarFixture().File("b", "3").Bytes(),
        ];
        Flattener flat = await Flattener.BuildAsync(
            [.. tars.Select(t => (Stream)new MemoryStream(t))],
            new ImageLimits(),
            ct
        );
        List<int> opened = [];
        await flat.WriteAsync(
            new RecordingWriter(),
            i =>
            {
                opened.Add(i);
                return new MemoryStream(tars[i]);
            },
            ct
        );
        Assert.Equal([1, 3], opened);
    }

    [Fact]
    public async Task HardLinkSurvivesWhiteoutOfOriginalName()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().File("a", "data").HardLink("b", "a"),
            new TarFixture().Whiteout("a")
        );
        Assert.False(w.Has("a"));
        Assert.Equal("data", w["b"].Content);
        Assert.Equal(1, w["b"].Meta.LinkCount);
    }

    [Fact]
    public async Task HardLinkToMissingTargetFails()
    {
        await Assert.ThrowsAsync<ImagePipelineException>(() =>
            RecordingWriter.FlattenAsync(new TarFixture().HardLink("b", "nope"))
        );
    }

    [Fact]
    public async Task SymlinksAndDevicesArePreserved()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture()
                .Dir("dev/")
                .CharDevice("dev/null", 1, 3)
                .Fifo("dev/fifo")
                .Symlink("abs", "/etc/passwd")
                .Symlink("rel", "../x")
        );
        Assert.Equal("/etc/passwd", w["abs"].LinkTo);
        Assert.Equal("../x", w["rel"].LinkTo);
        Assert.Equal(NodeKind.CharDevice, w["dev/null"].Meta.Kind);
        Assert.Equal(1, w["dev/null"].Meta.DevMajor);
        Assert.Equal(3, w["dev/null"].Meta.DevMinor);
        Assert.Equal(NodeKind.Fifo, w["dev/fifo"].Meta.Kind);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/../../evil")]
    [InlineData("/../evil")]
    public async Task EntriesAboveTheRootAreRejected(string name)
    {
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            RecordingWriter.FlattenAsync(new TarFixture(TarEntryFormat.Pax).File(name, "x"))
        );
        Assert.Contains("outside the image root", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PathsAreNormalised()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().File("./a//b/./c", "x").File("/abs/d", "y").File("a/x/../e", "z")
        );
        Assert.True(w.Has("a/b/c"));
        Assert.True(w.Has("abs/d"));
        Assert.True(w.Has("a/e"));
    }

    [Fact]
    public async Task DirectoriesComeBeforeTheirContents()
    {
        RecordingWriter w = await RecordingWriter.FlattenAsync(
            new TarFixture().File("z/y/x", "1").Symlink("z/l", "x").Dir("a/")
        );
        List<string> order = [.. w.Items.Select(i => i.Path)];
        Assert.Equal("", order[0]);
        foreach (
            RecordingWriter.Entry item in w.Items.Where(i =>
                i.Path.Contains('/', StringComparison.Ordinal)
            )
        )
        {
            string parent = item.Path[..item.Path.LastIndexOf('/')];
            Assert.True(
                order.IndexOf(parent) < order.IndexOf(item.Path),
                $"{parent} before {item.Path}"
            );
        }
    }

    [Theory]
    [InlineData(TarEntryFormat.V7)]
    [InlineData(TarEntryFormat.Ustar)]
    [InlineData(TarEntryFormat.Gnu)]
    [InlineData(TarEntryFormat.Pax)]
    public async Task ReadsAllTarFormatsIncludingLongNames(TarEntryFormat format)
    {
        string longName = string.Join('/', Enumerable.Repeat("directory-name", 12)) + "/file";
        TarFixture fixture = new TarFixture(format).File("short", "s");
        if (format != TarEntryFormat.V7 && format != TarEntryFormat.Ustar)
            fixture.File(longName, "long");
        RecordingWriter w = await RecordingWriter.FlattenAsync(fixture);
        Assert.Equal("s", w["short"].Content);
        if (format != TarEntryFormat.V7 && format != TarEntryFormat.Ustar)
            Assert.Equal("long", w[longName].Content);
    }

    [Fact]
    public async Task CorruptTarIsRejectedClearly()
    {
        byte[] bytes = new TarFixture().File("a", "x").Bytes();
        bytes[148] ^= 0x55; // break the header checksum
        Assert.Contains("not a valid tar", await RejectionAsync(bytes), StringComparison.Ordinal);
    }

    private static async Task<string> RejectionAsync(byte[] tar, ImageLimits? limits = null)
    {
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            Flattener.BuildAsync(
                [new MemoryStream(tar)],
                limits ?? new ImageLimits(),
                TestContext.Current.CancellationToken
            )
        );
        return e.Message;
    }

    [Theory]
    [InlineData(700)] // inside the file's data
    [InlineData(200)] // inside its header
    public async Task TruncatedTarIsRejectedClearly(int length)
    {
        byte[] bytes = new TarFixture(TarEntryFormat.Ustar).File("a", new byte[5000]).Bytes();
        Assert.Contains(
            "not a valid tar",
            await RejectionAsync(bytes[..length]),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task SparseFilesAreRejectedClearly()
    {
        using MemoryStream tar = new();
        RawTar.WriteSparseFile(tar, "s");
        RawTar.WriteEnd(tar);
        Assert.Contains(
            "SparseFile",
            await RejectionAsync(tar.ToArray()),
            StringComparison.Ordinal
        );
    }

    /// <summary>The marker's place among its layer's entries must not matter.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpaqueRemovesLowerFilesAtAnyDepthWhereverItStands(bool markerFirst)
    {
        TarFixture lower = new TarFixture()
            .File("a/b/old", "lower")
            .File("a/c/old", "lower")
            .File("a/gone", "lower")
            .File("kept", "lower");
        TarFixture upper = new();
        if (markerFirst)
            upper.Opaque("a");
        upper.Dir("a/").Dir("a/b/").File("a/c/new", "upper");
        if (!markerFirst)
            upper.Opaque("a");
        RecordingWriter w = await RecordingWriter.FlattenAsync(lower, upper);
        Assert.Equal(
            ["", "a", "a/b", "a/c", "a/c/new", "kept"], // "" is the root
            w.Items.Select(i => i.Path).Order(StringComparer.Ordinal)
        );
    }

    [Fact]
    public async Task GlobalPaxHeadersAreSkipped()
    {
        using MemoryStream tar = new();
        using (TarWriter writer = new(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(
                new PaxGlobalExtendedAttributesTarEntry(
                    new Dictionary<string, string> { ["comment"] = "a commit id" }
                )
            );
            writer.WriteEntry(
                new PaxTarEntry(TarEntryType.RegularFile, "f")
                {
                    DataStream = new MemoryStream("x"u8.ToArray()),
                }
            );
        }
        CancellationToken ct = TestContext.Current.CancellationToken;
        Flattener flat = await Flattener.BuildAsync([tar], new ImageLimits(), ct);
        RecordingWriter w = new();
        await flat.WriteAsync(w, _ => new MemoryStream(tar.ToArray()), ct);
        Assert.Equal("x", w["f"].Content);
    }

    [Fact]
    public async Task VeryLongPathsAreRejected()
    {
        byte[] tar = new TarFixture()
            .File(string.Join('/', Enumerable.Repeat("d", 20_000)), "x")
            .Bytes();
        Assert.Contains(
            "longer than Linux allows",
            await RejectionAsync(tar),
            StringComparison.Ordinal
        );
    }

    /// <summary>As deep as a path can be, on a thread with a small stack: walking the tree must not recurse.</summary>
    [Fact]
    public async Task TheDeepestAllowedTreeIsWrittenOnASmallStack()
    {
        string path = string.Join('/', Enumerable.Repeat("d", 2048));
        TaskCompletionSource<RecordingWriter> done = new();
        Thread thread = new(
            () =>
            {
                try
                {
                    done.SetResult(
                        RecordingWriter
                            .FlattenAsync(new TarFixture().File(path, "x"))
                            .GetAwaiter()
                            .GetResult()
                    );
                }
                catch (Exception e)
                {
                    done.SetException(e);
                }
            },
            256 * 1024
        );
        thread.Start();
        Assert.Equal("x", (await done.Task)[path].Content);
    }

    [Fact]
    public async Task HeaderLimitsAreEnforced()
    {
        byte[] files = new TarFixture().File("a", "").File("b", "").File("c", "").Bytes();
        Assert.Contains(
            "more than 2 tar entries",
            await RejectionAsync(files, new ImageLimits { MaxEntries = 2 }),
            StringComparison.Ordinal
        );

        byte[] bigHeader = new TarFixture()
            .FileWithXattrs("f", [], ("user.big", new byte[2 << 20]))
            .Bytes();
        Assert.Contains("too large", await RejectionAsync(bigHeader), StringComparison.Ordinal);

        TarFixture many = new();
        for (int i = 0; i < 4; i++)
            many.FileWithXattrs($"f{i}", [], ("user.x", new byte[50_000]));
        Assert.Contains(
            "in total",
            await RejectionAsync(
                many.Bytes(),
                new ImageLimits { MaxTotalExtendedHeaderBytes = 150_000 }
            ),
            StringComparison.Ordinal
        );
    }
}
