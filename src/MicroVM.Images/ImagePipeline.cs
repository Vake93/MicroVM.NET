namespace MicroVM.Images;

/// <summary>How the image reaches the guest (SPEC D8).</summary>
internal enum RootfsFormat
{
    /// <summary>A read-only EROFS disk under a tmpfs overlay. The initramfs holds only the agent.</summary>
    Erofs,

    /// <summary>The whole image in the initramfs, under /rootfs. Held in RAM; loses xattrs.</summary>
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
internal sealed class ImagePipeline(
    BlobStore store,
    ImageLimits limits,
    RegistrySession registries,
    bool preferCached = false
)
{
    /// <summary>Conversions in progress in this process, by the file they make.</summary>
    static readonly SharedWork Conversions = new();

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
            : await new RegistryClient(registries, store, limits, preferCached)
                .PullAsync(ImageName.Parse(reference), want, ct)
                .ConfigureAwait(false);
    }

    public async Task<PreparedImage> PrepareAsync(
        string reference,
        bool isArchive,
        string agentPath,
        RootfsFormat format,
        CancellationToken ct
    )
    {
        ResolvedImage image = await ResolveAsync(reference, isArchive, ct).ConfigureAwait(false);
        Agent agent = new(agentPath, await HashAgentAsync(agentPath, ct).ConfigureAwait(false));
        return format switch
        {
            RootfsFormat.Erofs => await PrepareErofsAsync(image, agent, ct).ConfigureAwait(false),
            _ => await PrepareInitramfsAsync(image, agent, ct).ConfigureAwait(false),
        };
    }

    /// <summary>The agent binary, and the first 12 hex digits of its SHA-256, which name the initrds made from it.</summary>
    sealed record Agent(string Path, string Hash);

    /// <summary>
    /// Hashes the agent from the file, so a start that finds its initrd cached never holds the agent (about 12 MB) in
    /// memory. Its bytes are read only to write a new initrd.
    /// </summary>
    static async Task<string> HashAgentAsync(string path, CancellationToken ct)
    {
        FileStream file = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1 << 16,
            useAsync: true
        );
        await using ConfiguredAsyncDisposable fileScope = file.ConfigureAwait(false);
        byte[] hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
        return Digest.FromHash(hash).Hex[..12];
    }

    string RootfsDir()
    {
        string dir = Path.Combine(store.Root, "rootfs");
        Directory.CreateDirectory(dir);
        return dir;
    }

    async Task<PreparedImage> PrepareErofsAsync(
        ResolvedImage image,
        Agent agent,
        CancellationToken ct
    )
    {
        string initrd = await PrepareAgentInitrdAsync(agent, ct).ConfigureAwait(false);
        string path = Path.Combine(RootfsDir(), $"{image.Id.Hex}-erofs{ErofsFormatVersion}.img");
        // Written under a temp name and renamed when complete, so a file with the final name is whole.
        if (File.Exists(path))
            return new PreparedImage(image, initrd, path, 0, Converted: false);

        await ConvertAsync(
                image,
                path,
                async (flat, file, workCt) =>
                {
                    // The UUID comes from the image, so the same image always gives the same bytes.
                    ErofsWriter writer = new(file, Convert.FromHexString(image.Id.Hex[..32]));
                    await flat.WriteAsync(writer, workCt).ConfigureAwait(false);
                    await writer.FinishAsync(workCt).ConfigureAwait(false);
                },
                ct
            )
            .ConfigureAwait(false);
        return new PreparedImage(image, initrd, path, 0, Converted: true);
    }

    /// <summary>
    /// Fetches and flattens the image and writes it to <paramref name="final"/>. Starts of the same image in this
    /// process share one conversion.
    /// </summary>
    Task ConvertAsync(
        ResolvedImage image,
        string final,
        Func<Flattener, FileStream, CancellationToken, Task> write,
        CancellationToken ct
    ) =>
        Conversions.RunAsync(
            final,
            async workCt =>
            {
                if (File.Exists(final))
                    return; // finished between the caller's check and now
                store.DeleteStaleTempFiles();
                using LayerTars layers = await new LayerStore(store)
                    .PrepareAsync(image, limits, workCt)
                    .ConfigureAwait(false);
                Flattener flat = await Flattener
                    .BuildAsync(layers, limits, workCt)
                    .ConfigureAwait(false);
                await WriteCachedAsync(final, Path.GetExtension(final), file =>
                        write(flat, file, workCt)
                    )
                    .ConfigureAwait(false);
            },
            ct
        );

    /// <summary>
    /// Writes a cache file under a temp name and renames it to <paramref name="final"/> when complete, so a file with
    /// the final name is always whole. If another process got there first, theirs is kept.
    /// </summary>
    async Task WriteCachedAsync(string final, string suffix, Func<FileStream, Task> write)
    {
        string temp = store.NewTempPath(suffix);
        try
        {
            FileStream file = new(
                temp,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                1 << 20,
                useAsync: false // sequential writes of whole buffers: faster than overlapped I/O
            );
            await using (file.ConfigureAwait(false))
            {
                await write(file).ConfigureAwait(false);
                file.Flush(flushToDisk: true); // later starts trust the name, also after a power loss
            }
            BlobStore.MoveIntoPlace(temp, final);
        }
        finally
        {
            BlobStore.TryDelete(temp);
        }
    }

    /// <summary>Our archive alone: /init and the mount points. Shared by every image with the same agent.</summary>
    async Task<string> PrepareAgentInitrdAsync(Agent agent, CancellationToken ct)
    {
        string path = Path.Combine(RootfsDir(), $"agent{InitramfsFormatVersion}-{agent.Hash}.cpio");
        if (File.Exists(path))
            return path;
        await WriteCachedAsync(path, ".cpio", file =>
                WriteBaseArchiveAsync(new CpioWriter(file), agent, imageFollows: false, ct)
            )
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return path;
    }

    /// <summary>Our base archive, with the agent streamed from its file into /init.</summary>
    static async Task WriteBaseArchiveAsync(
        CpioWriter cpio,
        Agent agent,
        bool imageFollows,
        CancellationToken ct
    )
    {
        FileStream init = new(
            agent.Path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1 << 16,
            useAsync: true
        );
        await using ConfiguredAsyncDisposable initScope = init.ConfigureAwait(false);
        await InitramfsWriter
            .WriteBaseArchiveAsync(cpio, init, init.Length, imageFollows, ct)
            .ConfigureAwait(false);
    }

    async Task<PreparedImage> PrepareInitramfsAsync(
        ResolvedImage image,
        Agent agent,
        CancellationToken ct
    )
    {
        string path = Path.Combine(
            RootfsDir(),
            $"{image.Id.Hex}-initramfs{InitramfsFormatVersion}-{agent.Hash}.cpio"
        );
        // The image's bytes in the archive: all of it but our own part, which is about as large as the agent.
        long ImageBytes() =>
            Math.Max(0, new FileInfo(path).Length - new FileInfo(agent.Path).Length);

        if (File.Exists(path))
            return new PreparedImage(image, path, null, ImageBytes(), Converted: false);
        await ConvertAsync(
                image,
                path,
                async (flat, file, workCt) =>
                {
                    CpioWriter cpio = new(file);
                    await WriteBaseArchiveAsync(cpio, agent, imageFollows: true, workCt)
                        .ConfigureAwait(false);
                    await flat.WriteAsync(new InitramfsWriter(cpio), workCt).ConfigureAwait(false);
                    cpio.WriteTrailer();
                },
                ct
            )
            .ConfigureAwait(false);
        return new PreparedImage(image, path, null, ImageBytes(), Converted: true);
    }
}
