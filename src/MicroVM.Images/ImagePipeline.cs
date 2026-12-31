using System.Diagnostics;

namespace MicroVM.Images;

/// <summary>A converted image, ready to boot.</summary>
/// <param name="InitrdPath">The initramfs in the cache: our archive, followed by the image when there is no disk.</param>
/// <param name="DiskPath">The EROFS image, or null when the initramfs holds the image.</param>
/// <param name="Converted">Whether this call converted the image, rather than finding it in the cache.</param>
internal sealed record PreparedImage(
    ResolvedImage Image,
    string InitrdPath,
    string? DiskPath,
    bool Converted
);

/// <summary>Makes the files a VM boots from out of an image, or finds them in the cache.</summary>
internal delegate Task<PreparedImage> PrepareRootfs(
    ImagePipeline pipeline,
    ResolvedImage image,
    AgentBinary agent,
    CancellationToken ct
);

/// <summary>Pull or read → flatten → rootfs. See SPEC section 7.</summary>
/// <param name="prepareRootfs">null = a read-only EROFS disk, and an initramfs that holds only the agent.</param>
/// <param name="login">For images in its registry. null = pull anonymously.</param>
/// <param name="onProgress">Hears about a download and a conversion; nothing if the image is already converted.</param>
internal sealed class ImagePipeline(
    BlobStore store,
    ImageLimits limits,
    RegistrySession registries,
    bool preferCached = false,
    PrepareRootfs? prepareRootfs = null,
    RegistryLogin? login = null,
    Action<ImageProgress>? onProgress = null
)
{
    /// <summary>Bump when the initramfs layout changes, so old cache entries are not reused.</summary>
    public const int InitramfsFormatVersion = 5;

    /// <summary>Bump when the EROFS output changes, so old cache entries are not reused.</summary>
    public const int ErofsFormatVersion = 3;

    /// <summary>Conversions in progress in this process, by the file they make.</summary>
    private static readonly SharedWork Conversions = new();

    private readonly PrepareRootfs _prepareRootfs = prepareRootfs
        ?? ((pipeline, image, agent, ct) => pipeline.PrepareErofsAsync(image, agent, ct));

    public async Task<PreparedImage> PrepareAsync(
        string reference,
        bool isArchive,
        string agentPath,
        CancellationToken ct
    )
    {
        AgentBinary agent = await AgentBinary.ReadAsync(agentPath, ct).ConfigureAwait(false);
        if (isArchive)
        {
            ResolvedImage image = await new ArchiveImageSource(store, limits)
                .LoadAsync(reference, OciPlatform.Current, ct)
                .ConfigureAwait(false);
            return await _prepareRootfs(this, image, agent, ct).ConfigureAwait(false);
        }

        ImageName name = ImageName.Parse(reference);
        RegistryClient client = new(registries, store, limits, preferCached, login);
        try
        {
            return await PullAndPrepareAsync(client, name, agent, ct).ConfigureAwait(false);
        }
        // The tag has moved, but the registry went away before the new image was complete.
        catch (RegistryUnavailableException e) when (!preferCached && client.HasCachedTag(name))
        {
            Trace.TraceWarning($"microvm: {e.Message} Using the cached image of {name}.");
            RegistryClient cached = new(registries, store, limits, preferCached: true, login);
            return await PullAndPrepareAsync(cached, name, agent, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The path of a converted file in the cache.</summary>
    public string RootfsPath(string name)
    {
        string dir = Path.Combine(store.Root, "rootfs");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    /// <summary>
    /// Fetches and flattens the image and writes it to <paramref name="final"/>. Starts of the same image in this
    /// process share one conversion.
    /// </summary>
    public Task ConvertAsync(
        ResolvedImage image,
        string final,
        Func<Flattener, FileStream, CancellationToken, Task> write,
        CancellationToken ct
    ) =>
        Conversions.RunAsync(
            final,
            async (report, workCt) =>
            {
                if (File.Exists(final))
                    return; // finished between the caller's check and now
                store.DeleteStaleTempFiles();
                ConversionProgress progress = new(report);
                using LayerTars layers = await new LayerStore(store)
                    .PrepareAsync(image, limits, progress, workCt)
                    .ConfigureAwait(false);
                Flattener flat = await Flattener
                    .BuildAsync(layers, limits, workCt)
                    .ConfigureAwait(false);
                flat.Progress = progress;
                await WriteCachedAsync(final, file => write(flat, file, workCt))
                    .ConfigureAwait(false);
                progress.Finish();
            },
            onProgress,
            ct
        );

    private async Task<PreparedImage> PullAndPrepareAsync(
        RegistryClient client,
        ImageName name,
        AgentBinary agent,
        CancellationToken ct
    )
    {
        ResolvedImage image = await client
            .PullAsync(name, OciPlatform.Current, ct)
            .ConfigureAwait(false);
        PreparedImage prepared = await _prepareRootfs(this, image, agent, ct).ConfigureAwait(false);
        await image.RecordTagAsync(ct).ConfigureAwait(false);
        return prepared;
    }

    private async Task<PreparedImage> PrepareErofsAsync(
        ResolvedImage image,
        AgentBinary agent,
        CancellationToken ct
    )
    {
        string initrd = await PrepareAgentInitrdAsync(agent, ct).ConfigureAwait(false);
        string path = RootfsPath($"{image.Id.Hex}-erofs{ErofsFormatVersion}.img");
        // Written under a temp name and renamed when complete, so a file with the final name is whole.
        if (File.Exists(path))
            return new PreparedImage(image, initrd, path, Converted: false);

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
        return new PreparedImage(image, initrd, path, Converted: true);
    }

    /// <summary>
    /// Writes under a temp name and renames when complete, so a file with the final name is always whole. If another
    /// process got there first, theirs is kept.
    /// </summary>
    private async Task WriteCachedAsync(string final, Func<FileStream, Task> write)
    {
        string temp = store.NewTempPath(Path.GetExtension(final));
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
    private async Task<string> PrepareAgentInitrdAsync(AgentBinary agent, CancellationToken ct)
    {
        string path = RootfsPath($"agent{InitramfsFormatVersion}-{agent.Hash}.cpio");
        if (File.Exists(path))
            return path;
        await WriteCachedAsync(path, file =>
                AgentArchive.WriteAsync(new CpioWriter(file), agent, imageFollows: false, ct)
            )
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return path;
    }
}
