using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MicroVM.Images;
using MicroVM.Tests;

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
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(data);
        return ms.ToArray();
    }

    string WriteArchive(params (string Name, byte[] Data)[] files) => WriteArchive(files, []);

    string WriteArchive((string Name, byte[] Data)[] files, (string Name, string Target)[] symlinks)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".tar");
        using var fs = File.Create(path);
        using var tar = new TarWriter(fs, TarEntryFormat.Pax);
        foreach (var (name, data) in files)
            tar.WriteEntry(
                new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data),
                }
            );
        foreach (var (name, target) in symlinks)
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
        var layer = new TarFixture().File("hello", "world").Bytes();
        var config = Config("amd64", layer);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(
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
        var path = WriteArchive(
            ("manifest.json", manifest),
            ("abc.json", config),
            ("l1/layer.tar", layer)
        );

        var image = await LoadAsync(path);
        Assert.Equal("test:1", image.Description);
        Assert.Equal(Digest.Of(config), image.Id);
        Assert.Equal(["/bin/sh"], Require.NotNull(image.Config.Config).Cmd);
        var layers = await new LayerStore(_store).PrepareAsync(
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
        var layer = new TarFixture().File("x", "y").Bytes();
        var config = Config("amd64", layer, layer);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "a/layer.tar", "b/layer.tar" } } }
        );
        var path = WriteArchive(
            [("manifest.json", manifest), ("c.json", config), ("a/layer.tar", layer)],
            [("b/layer.tar", "../a/layer.tar")]
        );
        var image = await LoadAsync(path);
        Assert.Equal(2, image.Layers.Count);
        Assert.Equal(image.Layers[0].BlobPath, image.Layers[1].BlobPath);
    }

    [Fact]
    public async Task LoadsOciLayoutWithGzipLayerAndIndex()
    {
        var layer = new TarFixture().File("f", "content").Bytes();
        var gz = Gzip(layer);
        var config = Config("amd64", layer);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(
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
        var armManifest = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 2 });
        var index = JsonSerializer.SerializeToUtf8Bytes(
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
        var path = WriteArchive(
            ("oci-layout", "{}"u8.ToArray()),
            ("index.json", index),
            (Blob(manifest), manifest),
            (Blob(armManifest), armManifest),
            (Blob(config), config),
            (Blob(gz), gz)
        );

        var image = await LoadAsync(path);
        Assert.Equal(Digest.Of(manifest), image.Id);
        var layers = await new LayerStore(_store).PrepareAsync(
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
        var layer = new TarFixture().File("a", "b").Bytes();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "l.tar" } } }
        );
        var path = WriteArchive(
            ("manifest.json", manifest),
            ("c.json", Config("arm64", layer)),
            ("l.tar", layer)
        );
        var e = await Assert.ThrowsAsync<ImagePipelineException>(() => LoadAsync(path));
        Assert.Contains("linux/arm64", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsLayerThatDoesNotMatchDiffId()
    {
        var layer = new TarFixture().File("a", "b").Bytes();
        var other = new TarFixture().File("a", "c").Bytes();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "l.tar" } } }
        );
        var path = WriteArchive(
            ("manifest.json", manifest),
            ("c.json", Config("amd64", layer)),
            ("l.tar", other)
        );
        var image = await LoadAsync(path);
        var e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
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
        var layer = new TarFixture().File("a", "b").Bytes();
        var config = Config("amd64", layer);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[]
            {
                new { Config = "blobs/sha256/" + new string('0', 64), Layers = new[] { "l.tar" } },
            }
        );
        var path = WriteArchive(
            ("manifest.json", manifest),
            ("blobs/sha256/" + new string('0', 64), config),
            ("l.tar", layer)
        );
        var e = await Assert.ThrowsAsync<ImagePipelineException>(() => LoadAsync(path));
        Assert.Contains("corrupt", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsArchiveWithSeveralImages()
    {
        var manifest = Encoding.UTF8.GetBytes(
            """[{"Config":"a","RepoTags":["x:1"],"Layers":[]},{"Config":"b","RepoTags":["y:2"],"Layers":[]}]"""
        );
        var e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("manifest.json", manifest)))
        );
        Assert.Contains("x:1", e.Message, StringComparison.Ordinal);
        Assert.Contains("y:2", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsNonImageArchive()
    {
        var e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(WriteArchive(("readme.txt", "hi"u8.ToArray())))
        );
        Assert.Contains("not a `docker save`", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsMissingFile()
    {
        var e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            LoadAsync(Path.Combine(_dir, "nope.tar"))
        );
        Assert.Contains("does not exist", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BlobStoreRejectsDigestMismatchAndLeavesNoTempFiles()
    {
        var data = "hello"u8.ToArray();
        var wrong = Digest.Of("other"u8);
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
