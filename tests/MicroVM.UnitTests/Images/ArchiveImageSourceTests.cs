using System.IO.Compression;
using System.Text.Json;

namespace MicroVM.UnitTests.Images;

public sealed class ArchiveImageSourceTests : IDisposable
{
    readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "microvm-tests",
        Guid.NewGuid().ToString("N")
    );
    readonly BlobStore _store;

    public ArchiveImageSourceTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new BlobStore(Path.Combine(_dir, "cache"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
    }

    static readonly Platform Amd64 = new() { Os = "linux", Architecture = "amd64" };

    static byte[] Config(string arch, params byte[][] uncompressedLayers) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                architecture = arch,
                os = "linux",
                config = new { Env = new[] { "PATH=/bin" }, Cmd = new[] { "/bin/sh" } },
                rootfs = new
                {
                    type = "layers",
                    diff_ids = uncompressedLayers.Select(l => Digest.Of(l).ToString()).ToArray(),
                },
            }
        );

    static byte[] Gzip(byte[] data)
    {
        using MemoryStream ms = new();
        using (GZipStream gz = new(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(data);
        return ms.ToArray();
    }

    string WriteArchive(params (string Name, byte[] Data)[] files) => WriteArchive(files, []);

    string WriteArchive((string Name, byte[] Data)[] files, (string Name, string Target)[] symlinks)
    {
        string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".tar");
        using FileStream fs = File.Create(path);
        using TarWriter tar = new(fs, TarEntryFormat.Pax);
        foreach ((string name, byte[] data) in files)
            tar.WriteEntry(
                new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data),
                }
            );
        foreach ((string name, string target) in symlinks)
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target });
        return path;
    }

    async Task<ResolvedImage> LoadAsync(string path) =>
        await new ArchiveImageSource(_store, new ImageLimits()).LoadAsync(
            path,
            Amd64,
            TestContext.Current.CancellationToken
        );

    [Fact]
    public async Task LoadsLegacyDockerSave()
    {
        byte[] layer = new TarFixture().File("hello", "world").Bytes();
        byte[] config = Config("amd64", layer);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[]
            {
                new
                {
                    Config = "abc.json",
                    RepoTags = new[] { "test:1" },
                    Layers = new[] { "l1/layer.tar" },
                },
            }
        );
        string path = WriteArchive(
            ("manifest.json", manifest),
            ("abc.json", config),
            ("l1/layer.tar", layer)
        );

        ResolvedImage image = await LoadAsync(path);
        Assert.Equal("test:1", image.Description);
        Assert.Equal(Digest.Of(config), image.Id);
        Assert.Equal(["/bin/sh"], Require.NotNull(image.Config.Config).Cmd);
        IReadOnlyList<string> layers = await new LayerStore(_store).PrepareAsync(
            image,
            new ImageLimits(),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(
            layer,
            await File.ReadAllBytesAsync(layers[0], TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task FollowsSymlinkedLayersInDockerSave()
    {
        byte[] layer = new TarFixture().File("x", "y").Bytes();
        byte[] config = Config("amd64", layer, layer);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "a/layer.tar", "b/layer.tar" } } }
        );
        string path = WriteArchive(
            [("manifest.json", manifest), ("c.json", config), ("a/layer.tar", layer)],
            [("b/layer.tar", "../a/layer.tar")]
        );
        CancellationToken ct = TestContext.Current.CancellationToken;
        ResolvedImage image = await LoadAsync(path);
        Assert.Equal(2, image.DiffIds.Count);
        Assert.Equal(await image.Layers.FetchAsync(0, ct), await image.Layers.FetchAsync(1, ct));
    }

    static (string Name, byte[] Data)[] OneLayer(byte[] layer) =>
        [
            (
                "manifest.json",
                JsonSerializer.SerializeToUtf8Bytes(
                    new[] { new { Config = "c.json", Layers = new[] { "l.tar" } } }
                )
            ),
            ("c.json", Config("amd64", layer)),
            ("l.tar", layer),
        ];

    [Fact]
    public async Task DecompressesAZstdLayer()
    {
        // yes "a line of a layer" | head -n 10000 | zstd -c (zstd 1.6.0)
        byte[] zstd = Convert.FromBase64String(
            "KLUv/aQgvwIA1AAAkGEgbGluZSBvZiBhIGxheWVyCgEA1v8rn2FNAAAIeQEAHD8dCAGIGGmf"
        );
        byte[] layer = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Repeat("a line of a layer\n", 10_000))
        );
        string path = WriteArchive([
            .. OneLayer(layer).Where(f => f.Name != "l.tar"),
            ("l.tar", zstd),
        ]);
        CancellationToken ct = TestContext.Current.CancellationToken;
        IReadOnlyList<string> layers = await new LayerStore(_store).PrepareAsync(
            await LoadAsync(path),
            new ImageLimits(),
            ct
        );
        Assert.Equal(layer, await File.ReadAllBytesAsync(layers[0], ct));
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(0.5)]
    [InlineData(0.8)]
    public async Task RejectsATruncatedArchive(double fraction)
    {
        byte[] layer = new TarFixture().File("a", new byte[100_000]).Bytes();
        string path = WriteArchive(OneLayer(layer));
        using (FileStream f = File.OpenWrite(path))
            f.SetLength((long)(f.Length * fraction));
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(path)
        );
        Assert.Contains("truncated", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"manifests":[null]}""")]
    [InlineData("""{"schemaVersion":2,"config":{"digest":"x"},"layers":[null]}""")]
    [InlineData("""{"schemaVersion":2,"config":{"digest":null},"layers":[]}""")]
    [InlineData("""{"schemaVersion":2,"config":{"digest":"sha256:00"},"layers":[]}""")]
    public async Task RejectsMalformedOciIndexes(string index) =>
        await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("index.json", Encoding.UTF8.GetBytes(index))))
        );

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"Config":"c.json","Layers":[null]}]""")]
    public async Task RejectsMalformedDockerManifests(string manifest) =>
        await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("manifest.json", Encoding.UTF8.GetBytes(manifest))))
        );

    /// <summary>index.json may be the manifest itself. The image then goes by that file's digest.</summary>
    [Fact]
    public async Task LoadsAnIndexThatIsItselfAManifest()
    {
        byte[] layer = new TarFixture().File("f", "x").Bytes();
        byte[] config = Config("amd64", layer);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schemaVersion = 2,
                config = new { digest = Digest.Of(config).ToString(), size = config.Length },
                layers = new[]
                {
                    new { digest = Digest.Of(layer).ToString(), size = layer.Length },
                },
            }
        );
        ResolvedImage image = await LoadAsync(
            WriteArchive(
                ("index.json", manifest),
                ("blobs/sha256/" + Digest.Of(config).Hex, config),
                ("blobs/sha256/" + Digest.Of(layer).Hex, layer)
            )
        );
        Assert.Equal(Digest.Of(manifest), image.Id);
    }

    [Fact]
    public async Task ConcurrentWritesOfOneTextFileSucceed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(_store.Root, "refs", "x");
        await Parallel.ForAsync(
            0,
            400,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (i, c) => await _store.WriteTextAsync(path, (i % 2).ToString(), c)
        );
        Assert.Contains(await File.ReadAllTextAsync(path, ct), (string[])["0", "1"]);
        Assert.Empty(Directory.GetFiles(_store.TempDir));
    }

    [Fact]
    public async Task LoadsOciLayoutWithGzipLayerAndIndex()
    {
        byte[] layer = new TarFixture().File("f", "content").Bytes();
        byte[] gz = Gzip(layer);
        byte[] config = Config("amd64", layer);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schemaVersion = 2,
                mediaType = MediaTypes.OciManifest,
                config = new
                {
                    mediaType = "application/vnd.oci.image.config.v1+json",
                    digest = Digest.Of(config).ToString(),
                    size = config.Length,
                },
                layers = new[]
                {
                    new
                    {
                        mediaType = "application/vnd.oci.image.layer.v1.tar+gzip",
                        digest = Digest.Of(gz).ToString(),
                        size = gz.Length,
                    },
                },
            }
        );
        byte[] armManifest = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 2 });
        byte[] index = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schemaVersion = 2,
                mediaType = MediaTypes.OciIndex,
                manifests = new object[]
                {
                    new
                    {
                        mediaType = MediaTypes.OciManifest,
                        digest = Digest.Of(armManifest).ToString(),
                        size = armManifest.Length,
                        platform = new { os = "linux", architecture = "arm64" },
                    },
                    new
                    {
                        mediaType = MediaTypes.OciManifest,
                        digest = Digest.Of(manifest).ToString(),
                        size = manifest.Length,
                        platform = new { os = "linux", architecture = "amd64" },
                    },
                },
            }
        );
        string Blob(byte[] b) => "blobs/sha256/" + Digest.Of(b).Hex;
        string path = WriteArchive(
            ("oci-layout", "{}"u8.ToArray()),
            ("index.json", index),
            (Blob(manifest), manifest),
            (Blob(armManifest), armManifest),
            (Blob(config), config),
            (Blob(gz), gz)
        );

        ResolvedImage image = await LoadAsync(path);
        Assert.Equal(Digest.Of(manifest), image.Id);
        IReadOnlyList<string> layers = await new LayerStore(_store).PrepareAsync(
            image,
            new ImageLimits(),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(
            layer,
            await File.ReadAllBytesAsync(layers[0], TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task RejectsWrongArchitectureListingIt()
    {
        byte[] layer = new TarFixture().File("a", "b").Bytes();
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "l.tar" } } }
        );
        string path = WriteArchive(
            ("manifest.json", manifest),
            ("c.json", Config("arm64", layer)),
            ("l.tar", layer)
        );
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(path)
        );
        Assert.Contains("linux/arm64", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsLayerThatDoesNotMatchDiffId()
    {
        byte[] layer = new TarFixture().File("a", "b").Bytes();
        byte[] other = new TarFixture().File("a", "c").Bytes();
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "l.tar" } } }
        );
        string path = WriteArchive(
            ("manifest.json", manifest),
            ("c.json", Config("amd64", layer)),
            ("l.tar", other)
        );
        ResolvedImage image = await LoadAsync(path);
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            new LayerStore(_store).PrepareAsync(
                image,
                new ImageLimits(),
                TestContext.Current.CancellationToken
            )
        );
        Assert.Contains("does not match", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsBlobWhoseNameDoesNotMatchContent()
    {
        byte[] layer = new TarFixture().File("a", "b").Bytes();
        byte[] config = Config("amd64", layer);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[]
            {
                new { Config = "blobs/sha256/" + new string('0', 64), Layers = new[] { "l.tar" } },
            }
        );
        string path = WriteArchive(
            ("manifest.json", manifest),
            ("blobs/sha256/" + new string('0', 64), config),
            ("l.tar", layer)
        );
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(path)
        );
        Assert.Contains("corrupt", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsArchiveWithSeveralImages()
    {
        byte[] manifest = Encoding.UTF8.GetBytes(
            """[{"Config":"a","RepoTags":["x:1"],"Layers":[]},{"Config":"b","RepoTags":["y:2"],"Layers":[]}]"""
        );
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("manifest.json", manifest)))
        );
        Assert.Contains("x:1", e.Message, StringComparison.Ordinal);
        Assert.Contains("y:2", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsNonImageArchive()
    {
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("readme.txt", "hi"u8.ToArray())))
        );
        Assert.Contains("not a `docker save`", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsAnArchiveWithASparseFile()
    {
        string path = Path.Combine(_dir, "sparse.tar");
        using (FileStream tar = File.Create(path))
        {
            RawTar.WriteSparseFile(tar, "s");
            RawTar.WriteEnd(tar);
        }
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(path)
        );
        Assert.Contains("SparseFile", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsMissingFile()
    {
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(Path.Combine(_dir, "nope.tar"))
        );
        Assert.Contains("does not exist", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BlobStoreRejectsDigestMismatchAndLeavesNoTempFiles()
    {
        byte[] data = "hello"u8.ToArray();
        Digest wrong = Digest.Of("other"u8);
        await Assert.ThrowsAsync<ImagePipelineException>(() =>
            _store.PutAsync(
                new MemoryStream(data),
                wrong,
                data.Length,
                100,
                TestContext.Current.CancellationToken
            )
        );
        Assert.False(_store.Has(wrong));
        Assert.Empty(Directory.GetFiles(_store.TempDir));
    }
}
