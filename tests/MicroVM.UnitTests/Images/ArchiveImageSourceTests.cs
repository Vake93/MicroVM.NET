using System.IO.Compression;
using System.Text.Json;

namespace MicroVM.UnitTests.Images;

public sealed class ArchiveImageSourceTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "microvm-tests",
        Guid.NewGuid().ToString("N")
    );
    private readonly BlobStore _store;

    public ArchiveImageSourceTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new BlobStore(
            Path.Combine(_dir, "cache"),
            HostPlatforms.Current.CreateUserDirectory
        );
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
    }

    private static readonly Platform Amd64 = new() { Os = "linux", Architecture = "amd64" };

    private static byte[] Config(string arch, params byte[][] uncompressedLayers) =>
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

    private static byte[] Gzip(byte[] data)
    {
        using MemoryStream ms = new();
        using (GZipStream gz = new(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(data);
        return ms.ToArray();
    }

    private string WriteArchive(params (string Name, byte[] Data)[] files) =>
        WriteArchive(files, []);

    private string WriteArchive(
        (string Name, byte[] Data)[] files,
        (string Name, string Target)[] symlinks
    )
    {
        string path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".tar");
        TarFixture tar = new();
        foreach ((string name, byte[] data) in files)
            tar.File(name, data);
        foreach ((string name, string target) in symlinks)
            tar.Symlink(name, target);
        File.WriteAllBytes(path, tar.Bytes());
        return path;
    }

    private async Task<ResolvedImage> LoadAsync(string path) =>
        await new ArchiveImageSource(_store, new ImageLimits()).LoadAsync(
            path,
            Amd64,
            TestContext.Current.CancellationToken
        );

    private async Task<LayerTars> PrepareLayersAsync(ResolvedImage image) =>
        await new LayerStore(_store).PrepareAsync(
            image,
            new ImageLimits(),
            progress: null,
            TestContext.Current.CancellationToken
        );

    /// <summary>The files of a one-layer `docker save` archive.</summary>
    /// <param name="stored">What l.tar holds, when it isn't the layer the config names.</param>
    private static (string Name, byte[] Data)[] OneLayer(
        byte[] layer,
        string arch = "amd64",
        byte[]? stored = null
    ) =>
        [
            (
                "manifest.json",
                JsonSerializer.SerializeToUtf8Bytes(
                    new[] { new { Config = "c.json", Layers = new[] { "l.tar" } } }
                )
            ),
            ("c.json", Config(arch, layer)),
            ("l.tar", stored ?? layer),
        ];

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
        IReadOnlyList<string> layers = await PrepareLayersAsync(image);
        Assert.Equal(
            layer,
            await File.ReadAllBytesAsync(layers[0], TestContext.Current.CancellationToken)
        );
    }

    /// <summary>A layer that isn't compressed is read from the cache, and stays there; only an unpacked one is temporary.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAnUnpackedLayerTakesATemporaryFile(bool compressed)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] layer = new TarFixture().File("x", "y").Bytes();
        ResolvedImage image = await LoadAsync(
            WriteArchive(OneLayer(layer, stored: compressed ? Gzip(layer) : layer))
        );
        string blob = await image.Layers.FetchAsync(0, progress: null, ct);
        using (LayerTars layers = await PrepareLayersAsync(image))
        {
            Assert.Equal(compressed ? 1 : 0, Directory.GetFiles(_store.TempDir).Length);
            Assert.Equal(!compressed, layers[0] == blob);
            Assert.Equal(layer, await File.ReadAllBytesAsync(layers[0], ct));
        }
        Assert.Empty(Directory.GetFiles(_store.TempDir));
        Assert.True(File.Exists(blob));
    }

    /// <summary>The blob is then a layer of another image, so it stays.</summary>
    [Fact]
    public async Task AnUncompressedLayerIsCheckedToo()
    {
        byte[] other = new TarFixture().File("x", "other").Bytes();
        ResolvedImage image = await LoadAsync(WriteArchive(OneLayer([1], stored: other)));
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            PrepareLayersAsync(image)
        );
        Assert.Contains("does not match the config's diff ID", e.Message, StringComparison.Ordinal);
        Assert.True(_store.Has(Digest.Of(other)));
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
        Assert.Equal(
            await image.Layers.FetchAsync(0, progress: null, ct),
            await image.Layers.FetchAsync(1, progress: null, ct)
        );
    }

    /// <summary>yes "a line of a layer" | head -n 10000 | zstd -c (zstd 1.6.0)</summary>
    private static readonly byte[] Zstd = Convert.FromBase64String(
        "KLUv/aQgvwIA1AAAkGEgbGluZSBvZiBhIGxheWVyCgEA1v8rn2FNAAAIeQEAHD8dCAGIGGmf"
    );

    /// <summary>Skippable frames: a magic number, the length, and bytes that mean nothing to the decoder.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("502A4D1800000000")]
    [InlineData("5F2A4D1803000000010203")]
    public async Task DecompressesAZstdLayer(string skippable)
    {
        byte[] zstd = [.. Convert.FromHexString(skippable), .. Zstd];
        byte[] layer = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Repeat("a line of a layer\n", 10_000))
        );
        string path = WriteArchive(OneLayer(layer, stored: zstd));
        IReadOnlyList<string> layers = await PrepareLayersAsync(await LoadAsync(path));
        Assert.Equal(
            layer,
            await File.ReadAllBytesAsync(layers[0], TestContext.Current.CancellationToken)
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData("502A4D1800000000")]
    public async Task RejectsATruncatedZstdLayer(string skippable)
    {
        byte[] zstd = [.. Convert.FromHexString(skippable), .. Zstd[..^10]];
        string path = WriteArchive(OneLayer([1], stored: zstd));
        ResolvedImage image = await LoadAsync(path);
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            PrepareLayersAsync(image)
        );
        Assert.Contains("could not be decompressed", e.Message, StringComparison.Ordinal);
    }

    /// <summary>As a registry's would be, and also when the cache has the blob already.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public async Task RejectsAnOciBlobOfAnotherSizeThanTheManifestGives(
        int configError,
        int layerError
    )
    {
        byte[] layer = new TarFixture().File("f", "x").Bytes();
        await PrepareLayersAsync(await LoadAsync(Archive(0, 0)));
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(async () =>
            await PrepareLayersAsync(await LoadAsync(Archive(configError, layerError)))
        );
        Assert.Matches(@"^Blob sha256:\w+ is \d+ bytes, expected \d+\.$", e.Message);
        await PrepareLayersAsync(await LoadAsync(Archive(0, 0)));

        string Archive(int configError, int layerError)
        {
            byte[] config = Config("amd64", layer);
            byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    schemaVersion = 2,
                    config = new
                    {
                        digest = Digest.Of(config).ToString(),
                        size = config.Length + configError,
                    },
                    layers = new[]
                    {
                        new
                        {
                            digest = Digest.Of(layer).ToString(),
                            size = layer.Length + layerError,
                        },
                    },
                }
            );
            return WriteArchive(
                ("index.json", manifest),
                ("blobs/sha256/" + Digest.Of(config).Hex, config),
                ("blobs/sha256/" + Digest.Of(layer).Hex, layer)
            );
        }
    }

    [Fact]
    public async Task RejectsATruncatedArchive()
    {
        byte[] layer = new TarFixture().File("a", new byte[100_000]).Bytes();
        string path = WriteArchive(OneLayer(layer));
        using (FileStream f = File.OpenWrite(path))
            f.SetLength(f.Length / 2);
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(path)
        );
        Assert.Contains("truncated", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"manifests":[null]}""", "null entry")]
    [InlineData("""{"schemaVersion":2,"config":{"digest":"x"},"layers":[null]}""", "null entry")]
    [InlineData("""{"schemaVersion":2,"config":{"digest":null},"layers":[]}""", "digest ''")]
    [InlineData(
        """{"schemaVersion":2,"config":{"digest":"sha256:00"},"layers":[]}""",
        "digest 'sha256:00'"
    )]
    public async Task RejectsMalformedOciIndexes(string index, string error)
    {
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("index.json", Encoding.UTF8.GetBytes(index))))
        );
        Assert.Contains(error, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"Config":"c.json","Layers":[null]}]""")]
    public async Task RejectsMalformedDockerManifests(string manifest)
    {
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("manifest.json", Encoding.UTF8.GetBytes(manifest))))
        );
        Assert.Contains("has no Config or Layers", e.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// As `docker buildx build --output type=oci` writes it: index.json leads to the image's own index, which also lists
    /// an attestation of the build.
    /// </summary>
    [Fact]
    public async Task FollowsANestedIndexToTheImage()
    {
        byte[] layer = new TarFixture().File("f", "content").Bytes();
        byte[] config = Config("amd64", layer);
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schemaVersion = 2,
                mediaType = MediaTypes.OciManifest,
                config = new { digest = Digest.Of(config).ToString(), size = config.Length },
                layers = new[]
                {
                    new { digest = Digest.Of(layer).ToString(), size = layer.Length },
                },
            }
        );
        byte[] inner = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schemaVersion = 2,
                mediaType = MediaTypes.OciIndex,
                manifests = new[]
                {
                    Entry("{}"u8.ToArray(), "unknown", "unknown"),
                    Entry(manifest, "linux", "amd64"),
                },
            }
        );
        byte[] index = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schemaVersion = 2,
                manifests = new[]
                {
                    new
                    {
                        mediaType = MediaTypes.OciIndex,
                        digest = Digest.Of(inner).ToString(),
                        size = inner.Length,
                    },
                },
            }
        );
        ResolvedImage image = await LoadAsync(
            WriteArchive(
                ("index.json", index),
                (Blob(inner), inner),
                (Blob(manifest), manifest),
                (Blob(config), config),
                (Blob(layer), layer)
            )
        );
        Assert.Equal(Digest.Of(manifest), image.Id);
        IReadOnlyList<string> layers = await PrepareLayersAsync(image);
        Assert.Equal(
            layer,
            await File.ReadAllBytesAsync(layers[0], TestContext.Current.CancellationToken)
        );

        static string Blob(byte[] b) => "blobs/sha256/" + Digest.Of(b).Hex;
        static object Entry(byte[] blob, string os, string architecture) =>
            new
            {
                mediaType = MediaTypes.OciManifest,
                digest = Digest.Of(blob).ToString(),
                size = blob.Length,
                platform = new { os, architecture },
            };
    }

    [Fact]
    public async Task IndexesNestedTooDeeplyAreRejected()
    {
        List<(string Name, byte[] Data)> files = [];
        byte[] inner = "{}"u8.ToArray();
        for (int i = 0; i <= OciPlatform.MaxIndexes; i++)
        {
            files.Add(("blobs/sha256/" + Digest.Of(inner).Hex, inner));
            inner = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    schemaVersion = 2,
                    manifests = new[]
                    {
                        new { digest = Digest.Of(inner).ToString(), size = inner.Length },
                    },
                }
            );
        }
        files.Add(("index.json", inner));
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive([.. files]))
        );
        Assert.Contains("nested too deeply", e.Message, StringComparison.Ordinal);
    }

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
        IReadOnlyList<string> layers = await PrepareLayersAsync(image);
        Assert.Equal(
            layer,
            await File.ReadAllBytesAsync(layers[0], TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task RejectsWrongArchitectureListingIt()
    {
        byte[] layer = new TarFixture().File("a", "b").Bytes();
        string path = WriteArchive(OneLayer(layer, arch: "arm64"));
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
        string path = WriteArchive(OneLayer(layer, stored: other));
        ResolvedImage image = await LoadAsync(path);
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            PrepareLayersAsync(image)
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
