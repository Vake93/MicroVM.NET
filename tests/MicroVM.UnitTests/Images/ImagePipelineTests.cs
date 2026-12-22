using System.Text.Json;

namespace MicroVM.UnitTests.Images;

public sealed class ImagePipelineTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("microvm-pipeline-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException) { }
    }

    /// <summary>A one-layer `docker save` archive.</summary>
    string WriteArchive(byte[] layer)
    {
        byte[] config = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                architecture = HostPlatform.Current.Architecture,
                os = "linux",
                config = new { Cmd = new[] { "/bin/sh" } },
                rootfs = new { type = "layers", diff_ids = new[] { Digest.Of(layer).ToString() } },
            }
        );
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "c.json", Layers = new[] { "l/layer.tar" } } }
        );
        string path = Path.Combine(_dir, "image.tar");
        using FileStream fs = File.Create(path);
        using TarWriter tar = new(fs, TarEntryFormat.Pax);
        foreach (
            (string name, byte[] data) in new[]
            {
                ("manifest.json", manifest),
                ("c.json", config),
                ("l/layer.tar", layer),
            }
        )
            tar.WriteEntry(
                new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(data),
                }
            );
        return path;
    }

    /// <summary>A stand-in agent binary: the pipeline only hashes it and copies it into the initrd.</summary>
    string WriteAgent(byte[] bytes)
    {
        string path = Path.Combine(_dir, "init");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public async Task ASecondPrepareSkipsConversion()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archive = WriteArchive(
            new TarFixture().Dir("etc/").File("etc/hostname", "x").Bytes()
        );
        using HttpClient http = new();
        ImagePipeline pipeline = new(
            new BlobStore(Path.Combine(_dir, "cache")),
            new ImageLimits(),
            http
        );
        string init = WriteAgent([1, 2, 3]);

        PreparedImage first = await pipeline.PrepareAsync(
            archive,
            true,
            init,
            RootfsFormat.Erofs,
            ct
        );
        Assert.True(first.Converted);
        string disk = Require.NotNull(first.DiskPath);
        DateTime written = File.GetLastWriteTimeUtc(disk);

        PreparedImage second = await pipeline.PrepareAsync(
            archive,
            true,
            init,
            RootfsFormat.Erofs,
            ct
        );
        Assert.False(second.Converted);
        Assert.Equal(disk, second.DiskPath);
        Assert.Equal(first.InitrdPath, second.InitrdPath);
        Assert.Equal(written, File.GetLastWriteTimeUtc(disk));
        Assert.Equal(0, second.RootfsBytes);
        Assert.Contains(
            "etc/hostname",
            ErofsReader.Read(await File.ReadAllBytesAsync(disk, ct)).Keys
        );
    }

    [Fact]
    public async Task TheAgentInitrdHoldsOnlyOurArchive()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string archive = WriteArchive(new TarFixture().File("big", new byte[100_000]).Bytes());
        using HttpClient http = new();
        ImagePipeline pipeline = new(
            new BlobStore(Path.Combine(_dir, "cache")),
            new ImageLimits(),
            http
        );
        PreparedImage prepared = await pipeline.PrepareAsync(
            archive,
            true,
            WriteAgent([7, 7]),
            RootfsFormat.Erofs,
            ct
        );
        List<CpioReader.Entry> entries = CpioReader.Read(
            await File.ReadAllBytesAsync(prepared.InitrdPath, ct)
        );
        Assert.Contains(entries, e => e.Name == "init");
        Assert.Contains(entries, e => e.Name == "rootfs");
        Assert.DoesNotContain(entries, e => e.Name.StartsWith("rootfs/", StringComparison.Ordinal));
    }
}
