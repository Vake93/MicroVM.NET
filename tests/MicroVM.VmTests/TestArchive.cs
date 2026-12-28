using MicroVM.Images;

namespace MicroVM.VmTests;

/// <summary>
/// A `docker save` archive of alpine plus one layer a test writes, in its own temp folder. Disposing deletes the folder
/// and what the library cached for the archive and that layer.
/// </summary>
internal sealed class TestArchive : IDisposable
{
    private readonly LayerTars _alpine;
    private readonly string _folder = Directory.CreateTempSubdirectory("microvm-archive-").FullName;
    private string? _layerHex;
    private string? _configHex;

    private TestArchive(LayerTars alpine) => _alpine = alpine;

    public string FilePath => Path.Combine(_folder, "image.tar");

    /// <summary>The config digest, the image's id.</summary>
    public string ConfigDigest =>
        _configHex ?? throw new InvalidOperationException("The archive was not written.");

    /// <param name="writeLayerAsync">Writes the layer tar to the given path; it also gets alpine's layers.</param>
    public static async Task<TestArchive> CreateAsync(
        Func<string, IReadOnlyList<string>, Task> writeLayerAsync,
        CancellationToken ct
    )
    {
        (LayerTars alpine, IReadOnlyList<string> env) = await TestImages.AlpineAsync(ct);
        TestArchive archive = new(alpine);
        try
        {
            string layer = Path.Combine(archive._folder, "layer.tar");
            await writeLayerAsync(layer, alpine);
            archive._layerHex = await TestImages.HashFileAsync(layer, ct);
            archive._configHex = await TestImages.WriteArchiveAsync(
                archive.FilePath,
                [.. alpine, layer],
                env,
                ct
            );
            File.Delete(layer); // the archive holds it, and it can be large
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
            TestImages.Forget([.. new[] { _configHex, _layerHex }.OfType<string>()]);
        }
        finally
        {
            _alpine.Dispose();
        }
    }
}
