using System.Globalization;

namespace MicroVM.Images;

/// <summary>How the image reaches the guest (SPEC D8).</summary>
internal enum RootfsFormat
{
    /// <summary>A read-only EROFS disk under a tmpfs overlay. The initramfs holds only the agent.</summary>
    Erofs,

    /// <summary>The whole image in the initramfs, under /rootfs (M1). Held in RAM; loses xattrs.</summary>
    Initramfs,
}

/// <summary>A converted image, ready to boot.</summary>
/// <param name="InitrdPath">The initramfs in the cache: our archive, followed by the image when it holds it.</param>
/// <param name="DiskPath">The EROFS image, or null when the initramfs holds the image.</param>
/// <param name="RootfsBytes">Bytes of image the initramfs holds, for the memory check. 0 with a disk.</param>
/// <param name="Converted">Whether this call converted the image, rather than finding it in the cache.</param>
internal sealed record PreparedImage(
    ResolvedImage Image,
    string InitrdPath,
    string? DiskPath,
    long RootfsBytes,
    bool Converted
);

/// <summary>Pull or read → flatten → rootfs. See SPEC section 7.</summary>
internal sealed class ImagePipeline(BlobStore store, ImageLimits limits, HttpClient http)
{
    /// <summary>Bump when the initramfs layout changes, so old cache entries are not reused.</summary>
    public const int InitramfsFormatVersion = 3;

    /// <summary>Bump when the EROFS output changes, so old cache entries are not reused.</summary>
    public const int ErofsFormatVersion = 1;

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

    public async Task<PreparedImage> PrepareAsync(
        string reference,
        bool isArchive,
        byte[] init,
        RootfsFormat format,
        CancellationToken ct
    )
    {
        ResolvedImage image = await ResolveAsync(reference, isArchive, ct).ConfigureAwait(false);
        return format switch
        {
            RootfsFormat.Erofs => await PrepareErofsAsync(image, init, ct).ConfigureAwait(false),
            _ => await PrepareInitramfsAsync(image, init, ct).ConfigureAwait(false),
        };
    }

    string RootfsDir()
    {
        string dir = Path.Combine(store.Root, "rootfs");
        Directory.CreateDirectory(dir);
        return dir;
    }

    async Task<PreparedImage> PrepareErofsAsync(
        ResolvedImage image,
        byte[] init,
        CancellationToken ct
    )
    {
        string initrd = await PrepareAgentInitrdAsync(init, ct).ConfigureAwait(false);
        string path = Path.Combine(RootfsDir(), $"{image.Id.Hex}-erofs{ErofsFormatVersion}.img");
        // Written under a temp name and renamed when complete, so a file with the final name is whole.
        if (File.Exists(path))
            return new PreparedImage(image, initrd, path, 0, Converted: false);

        Flattener flat = await FlattenAsync(image, ct).ConfigureAwait(false);
        string temp = store.NewTempPath(".img");
        try
        {
            await using (
                FileStream file = new(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    1 << 20,
                    useAsync: true
                )
            )
            {
                // The UUID comes from the image, so the same image always gives the same bytes.
                ErofsWriter writer = new(file, Convert.FromHexString(image.Id.Hex[..32]));
                await flat.WriteAsync(writer, ct).ConfigureAwait(false);
                await writer.FinishAsync(ct).ConfigureAwait(false);
            }
            BlobStore.MoveIntoPlace(temp, path);
        }
        finally
        {
            BlobStore.TryDelete(temp);
        }
        return new PreparedImage(image, initrd, path, 0, Converted: true);
    }

    /// <summary>Our archive alone: /init and the mount points. Shared by every image with the same agent.</summary>
    async Task<string> PrepareAgentInitrdAsync(byte[] init, CancellationToken ct)
    {
        string path = Path.Combine(
            RootfsDir(),
            $"agent{InitramfsFormatVersion}-{Digest.Of(init).Hex[..12]}.cpio"
        );
        if (File.Exists(path))
            return path;
        string temp = store.NewTempPath(".cpio");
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
                InitramfsWriter.WriteBaseArchive(new CpioWriter(file), init, imageFollows: false);
            BlobStore.MoveIntoPlace(temp, path);
        }
        finally
        {
            BlobStore.TryDelete(temp);
        }
        ct.ThrowIfCancellationRequested();
        return path;
    }

    async Task<Flattener> FlattenAsync(ResolvedImage image, CancellationToken ct)
    {
        IReadOnlyList<string> layers = await new LayerStore(store)
            .PrepareAsync(image, limits, ct)
            .ConfigureAwait(false);
        return await Flattener.BuildAsync(layers, ct).ConfigureAwait(false);
    }

    async Task<PreparedImage> PrepareInitramfsAsync(
        ResolvedImage image,
        byte[] init,
        CancellationToken ct
    )
    {
        string initHash = Digest.Of(init).Hex[..12];
        string path = Path.Combine(
            RootfsDir(),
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
            return new PreparedImage(image, path, null, cachedSize, Converted: false);

        Flattener flat = await FlattenAsync(image, ct).ConfigureAwait(false);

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
                InitramfsWriter.WriteBaseArchive(cpio, init, imageFollows: true);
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
        return new PreparedImage(image, path, null, imageBytes, Converted: true);
    }
}
