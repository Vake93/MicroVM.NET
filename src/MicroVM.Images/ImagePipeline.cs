using System.Globalization;

namespace MicroVM.Images;

/// <summary>A converted image, ready to boot.</summary>
/// <param name="InitrdPath">The initramfs in the cache: our archive followed by the image.</param>
/// <param name="RootfsBytes">Size of the image part, for the memory check.</param>
internal sealed record PreparedImage(ResolvedImage Image, string InitrdPath, long RootfsBytes);

/// <summary>Pull or read → flatten → rootfs. See SPEC section 7.</summary>
internal sealed class ImagePipeline(BlobStore store, ImageLimits limits, HttpClient http)
{
    /// <summary>Bump when the initramfs layout changes, so old cache entries are not reused.</summary>
    public const int InitramfsFormatVersion = 2;

    public async Task<ResolvedImage> ResolveAsync(
        string reference,
        bool isArchive,
        CancellationToken ct
    )
    {
        Platform want = HostPlatform.Current;
        return isArchive
            ? await new ArchiveImageSource(store, limits)
                .LoadAsync(reference, want, ct)
                .ConfigureAwait(false)
            : await new RegistryClient(http, store, limits)
                .PullAsync(ImageName.Parse(reference), want, ct)
                .ConfigureAwait(false);
    }

    public async Task<PreparedImage> PrepareInitramfsAsync(
        string reference,
        bool isArchive,
        byte[] init,
        CancellationToken ct
    )
    {
        ResolvedImage image = await ResolveAsync(reference, isArchive, ct).ConfigureAwait(false);
        string initHash = Digest.Of(init).Hex[..12];
        string dir = Path.Combine(store.Root, "rootfs");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(
            dir,
            $"{image.Id.Hex}-initramfs{InitramfsFormatVersion}-{initHash}.cpio"
        );
        string sizePath = path + ".size";

        if (
            File.Exists(path)
            && File.Exists(sizePath)
            && long.TryParse(
                await File.ReadAllTextAsync(sizePath, ct).ConfigureAwait(false),
                out long cachedSize
            )
        )
            return new PreparedImage(image, path, cachedSize);

        IReadOnlyList<string> layers = await new LayerStore(store)
            .PrepareAsync(image, limits, ct)
            .ConfigureAwait(false);
        Flattener flat = await Flattener.BuildAsync(layers, ct).ConfigureAwait(false);

        string temp = store.NewTempPath(".cpio");
        long imageBytes;
        try
        {
            await using (
                FileStream file = new(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    1 << 20,
                    useAsync: true
                )
            )
            {
                CpioWriter cpio = new(file);
                InitramfsWriter.WriteBaseArchive(cpio, init);
                long start = cpio.Position;
                await flat.WriteAsync(new InitramfsWriter(cpio), ct).ConfigureAwait(false);
                cpio.WriteTrailer();
                imageBytes = cpio.Position - start;
            }
            string sizeTemp = store.NewTempPath();
            await File.WriteAllTextAsync(
                    sizeTemp,
                    imageBytes.ToString(CultureInfo.InvariantCulture),
                    ct
                )
                .ConfigureAwait(false);
            BlobStore.MoveIntoPlace(temp, path);
            File.Move(sizeTemp, sizePath, overwrite: true);
        }
        finally
        {
            BlobStore.TryDelete(temp);
        }
        return new PreparedImage(image, path, imageBytes);
    }
}
