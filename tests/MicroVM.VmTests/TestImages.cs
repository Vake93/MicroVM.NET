using System.Formats.Tar;
using System.Text.Json;
using MicroVM.Hosting;
using MicroVM.Images;

namespace MicroVM.VmTests;

/// <summary>Builds `docker save` archives from alpine's layers plus layers a test generates.</summary>
internal static class TestImages
{
    /// <summary>alpine's uncompressed layer tars, to be disposed, and its environment.</summary>
    public static async Task<(LayerTars Layers, IReadOnlyList<string> Env)> AlpineAsync(
        CancellationToken ct
    )
    {
        BlobStore store = new(BlobStore.DefaultRoot, HostPlatforms.Current.CreateUserDirectory);
        ImageLimits limits = new();
        ResolvedImage image = await new RegistryClient(
            RegistrySession.Shared,
            store,
            limits
        ).PullAsync(ImageName.Parse("alpine"), OciPlatform.Current, ct);
        LayerTars layers = await new LayerStore(store).PrepareAsync(
            image,
            limits,
            progress: null,
            ct
        );
        await image.RecordTagAsync(ct);
        return (layers, image.Config.Config?.Env ?? []);
    }

    /// <summary>A file's content in the topmost layer that has it.</summary>
    public static async Task<byte[]> ReadFileAsync(
        IReadOnlyList<string> layers,
        string path,
        CancellationToken ct
    )
    {
        byte[]? found = null;
        foreach (string layer in layers)
        {
            await using FileStream file = File.OpenRead(layer);
            await using TarReader tar = new(file);
            TarEntry? e;
            while ((e = await tar.GetNextEntryAsync(copyData: false, ct)) is not null)
            {
                if (e.Name.TrimStart('.', '/') != path || e.DataStream is null)
                    continue;
                using MemoryStream ms = new();
                await e.DataStream.CopyToAsync(ms, ct);
                found = ms.ToArray();
            }
        }
        return found ?? throw new InvalidOperationException($"'{path}' is in no layer.");
    }

    /// <summary>
    /// Deletes cache files named after these digests (layer blobs and tars, converted images), so large test images
    /// don't stay in the user's cache.
    /// </summary>
    public static void Forget(params string[] hexDigests)
    {
        string root = BlobStore.DefaultRoot;
        if (!Directory.Exists(root))
            return;
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            if (hexDigests.Any(h => Path.GetFileName(file).Contains(h, StringComparison.Ordinal)))
                File.Delete(file);
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using FileStream f = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
    }

    /// <summary>A `docker save` archive of these uncompressed layer tars. Returns the config digest, the image's id.</summary>
    public static async Task<string> WriteArchiveAsync(
        string path,
        IReadOnlyList<string> layers,
        IReadOnlyList<string> env,
        CancellationToken ct
    )
    {
        List<string> diffIds = [];
        foreach (string layer in layers)
            diffIds.Add("sha256:" + await HashFileAsync(layer, ct));
        byte[] config = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                architecture = OciPlatform.Current.Architecture,
                os = "linux",
                config = new { Env = env, Cmd = new[] { "/bin/sh" } },
                rootfs = new { type = "layers", diff_ids = diffIds },
            }
        );
        List<string> names = [.. layers.Select((_, i) => $"l{i}/layer.tar")];
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new[] { new { Config = "config.json", Layers = names } }
        );
        await using FileStream archive = File.Create(path);
        await using TarWriter tar = new(archive, TarEntryFormat.Pax);
        await tar.WriteEntryAsync(
            new PaxTarEntry(TarEntryType.RegularFile, "manifest.json")
            {
                DataStream = new MemoryStream(manifest),
            },
            ct
        );
        await tar.WriteEntryAsync(
            new PaxTarEntry(TarEntryType.RegularFile, "config.json")
            {
                DataStream = new MemoryStream(config),
            },
            ct
        );
        for (int i = 0; i < layers.Count; i++)
            await tar.WriteEntryAsync(layers[i], names[i], ct);
        return Convert.ToHexStringLower(SHA256.HashData(config));
    }
}
