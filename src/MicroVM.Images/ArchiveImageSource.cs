using System.Formats.Tar;

namespace MicroVM.Images;

/// <summary>Reads a `docker save` archive or an OCI image layout archive into the blob store.</summary>
internal sealed class ArchiveImageSource(BlobStore store, ImageLimits limits)
{
    public async Task<ResolvedImage> LoadAsync(
        string archivePath,
        Platform want,
        CancellationToken ct
    )
    {
        string path = Path.GetFullPath(archivePath);
        if (!File.Exists(path))
            throw new ImagePipelineException($"Image archive '{path}' does not exist.");
        string what = $"archive '{Path.GetFileName(path)}'";
        return await ReadingAsync(what, () => LoadAsync(path, what, want, ct))
            .ConfigureAwait(false);
    }

    async Task<ResolvedImage> LoadAsync(
        string path,
        string what,
        Platform want,
        CancellationToken ct
    )
    {
        // Finds a truncated archive, and headers too large to read into memory, before TarReader opens it.
        FileStream file = File.OpenRead(path);
        await using (file.ConfigureAwait(false))
            await TarXattrs.ReadAsync(file, new HeaderBudget(limits), ct).ConfigureAwait(false);

        Dictionary<string, byte[]> top = await ReadFilesAsync(
                path,
                n => n is "manifest.json" or "index.json",
                limits.MaxManifestBytes,
                ct
            )
            .ConfigureAwait(false);
        if (top.TryGetValue("manifest.json", out byte[]? dockerManifest))
            return await LoadDockerSaveAsync(path, what, dockerManifest, want, ct)
                .ConfigureAwait(false);
        if (top.TryGetValue("index.json", out byte[]? ociIndex))
            return await LoadOciLayoutAsync(path, what, ociIndex, want, ct).ConfigureAwait(false);
        throw new ImagePipelineException(
            $"{what} is not a `docker save` or OCI image archive: it has no manifest.json or index.json."
        );
    }

    /// <summary>Names the archive in errors from reading it.</summary>
    static async Task<T> ReadingAsync<T>(string what, Func<Task<T>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (EndOfStreamException e)
        {
            throw new ImagePipelineException($"{what} is truncated: {e.Message}", e);
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or OverflowException)
        {
            throw new ImagePipelineException($"{what} is not a valid tar archive: {e.Message}", e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ImagePipelineException($"{what} could not be read: {e.Message}", e);
        }
    }

    /// <summary>
    /// The layers, copied into the blob store together on first use: finding any one means reading the archive, and a
    /// converted image needs none.
    /// </summary>
    sealed class Blobs(ArchiveImageSource source, string path, string[] names, string what)
        : ILayerBlobs
    {
        readonly SemaphoreSlim _gate = new(1, 1);
        Dictionary<string, string>? _stored;

        public async Task<string> FetchAsync(int index, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _stored ??= await ReadingAsync(what, () =>
                        source.CopyToStoreAsync(path, names, what, ct)
                    )
                    .ConfigureAwait(false);
                return _stored[names[index]];
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    async Task<ResolvedImage> LoadDockerSaveAsync(
        string path,
        string what,
        byte[] manifestJson,
        Platform want,
        CancellationToken ct
    )
    {
        List<DockerSaveManifestEntry> entries = Json.Parse(
            manifestJson,
            OciJsonContext.Default.ListDockerSaveManifestEntry,
            $"manifest.json in {what}"
        );
        if (entries.Count == 0)
            throw new ImagePipelineException($"{what} contains no images.");
        if (entries.Count > 1)
        {
            IEnumerable<string> tags = entries.Select(e =>
                e?.RepoTags is { Count: > 0 } t ? string.Join(" ", t) : "(untagged)"
            );
            throw new ImagePipelineException(
                $"{what} contains {entries.Count} images ({string.Join("; ", tags)}). Save one image per archive."
            );
        }
        DockerSaveManifestEntry? entry = entries[0];
        if (entry?.Config is null || entry.Layers is null || entry.Layers.Any(l => l is null))
            throw new ImagePipelineException($"manifest.json in {what} has no Config or Layers.");
        if (entry.Layers.Count > limits.MaxLayers)
            throw new ImagePipelineException(
                $"{what} has {entry.Layers.Count} layers; the limit is {limits.MaxLayers}."
            );
        string name = entry.RepoTags is { Count: > 0 } rt ? rt[0] : what;

        string configName = Normalize(entry.Config);
        byte[] configBytes = (
            await ReadFilesAsync(path, n => n == configName, limits.MaxConfigBytes, ct)
                .ConfigureAwait(false)
        ).GetValueOrDefault(configName)
            ?? throw new ImagePipelineException(
                $"{what} is missing its config file '{configName}'."
            );
        Digest configDigest = Digest.Of(configBytes);
        CheckNameMatchesDigest(configName, configDigest, what);
        using (MemoryStream ms = new(configBytes, writable: false))
            await store
                .PutAsync(ms, configDigest, configBytes.Length, configBytes.Length, ct)
                .ConfigureAwait(false);
        ImageConfigFile config = Json.Parse(
            configBytes,
            OciJsonContext.Default.ImageConfigFile,
            $"config of {name}"
        );
        HostPlatform.CheckConfig(config, want, name);

        Digest[] diffIds = ResolvedImage.ParseDiffIds(config, entry.Layers.Count, name);
        string[] layerNames = [.. entry.Layers.Select(Normalize)];
        return new ResolvedImage(
            name,
            configDigest,
            config,
            diffIds,
            new Blobs(this, path, layerNames, what)
        );
    }

    async Task<ResolvedImage> LoadOciLayoutAsync(
        string path,
        string what,
        byte[] indexJson,
        Platform want,
        CancellationToken ct
    )
    {
        ManifestDocument doc = ManifestDocument.Parse(indexJson, $"index.json in {what}");
        Digest manifestDigest = Digest.Of(indexJson);
        byte[] manifestBytes = indexJson;
        for (int depth = 0; ; depth++)
        {
            if (depth > 4)
                throw new ImagePipelineException($"{what}: image indexes are nested too deeply.");
            if (doc.Config is not null && doc.Layers is not null)
                break;
            List<Descriptor> manifests = doc.Manifests ?? [];
            if (manifests.Count == 0)
                throw new ImagePipelineException($"{what} contains no images.");
            Descriptor chosen =
                manifests.Count == 1 && manifests[0].Platform is null
                    ? manifests[0]
                    : HostPlatform.Select(doc, want, what);
            manifestDigest = Digest.Parse(chosen.Digest);
            manifestBytes = await ReadBlobAsync(
                    path,
                    manifestDigest,
                    limits.MaxManifestBytes,
                    what,
                    ct
                )
                .ConfigureAwait(false);
            doc = ManifestDocument.Parse(manifestBytes, $"manifest {manifestDigest} in {what}");
        }
        // The loop above only ends once both are set.
        List<Descriptor> layerDescriptors = doc.Layers
            ?? throw new ImagePipelineException($"{what}: the manifest has no layers.");
        Descriptor configDescriptor = doc.Config
            ?? throw new ImagePipelineException($"{what}: the manifest has no config.");
        if (layerDescriptors.Count > limits.MaxLayers)
            throw new ImagePipelineException(
                $"{what} has {layerDescriptors.Count} layers; the limit is {limits.MaxLayers}."
            );

        Digest configDigest = Digest.Parse(configDescriptor.Digest);
        byte[] configBytes = await ReadBlobAsync(
                path,
                configDigest,
                limits.MaxConfigBytes,
                what,
                ct
            )
            .ConfigureAwait(false);
        using (MemoryStream ms = new(configBytes, writable: false))
            await store
                .PutAsync(ms, configDigest, configBytes.Length, configBytes.Length, ct)
                .ConfigureAwait(false);
        ImageConfigFile config = Json.Parse(
            configBytes,
            OciJsonContext.Default.ImageConfigFile,
            $"config in {what}"
        );
        HostPlatform.CheckConfig(config, want, what);

        Digest[] diffIds = ResolvedImage.ParseDiffIds(config, layerDescriptors.Count, what);
        string[] names = [.. layerDescriptors.Select(l => BlobName(Digest.Parse(l.Digest)))];
        return new ResolvedImage(
            what,
            manifestDigest,
            config,
            diffIds,
            new Blobs(this, path, names, what)
        );
    }

    static string BlobName(Digest d) => "blobs/sha256/" + d.Hex;

    static void CheckNameMatchesDigest(string name, Digest actual, string what)
    {
        if (name.StartsWith("blobs/sha256/", StringComparison.Ordinal) && name[13..] != actual.Hex)
            throw new ImagePipelineException(
                $"{what}: '{name}' does not match its content digest {actual}. The archive is corrupt."
            );
    }

    async Task<byte[]> ReadBlobAsync(
        string path,
        Digest digest,
        long max,
        string what,
        CancellationToken ct
    )
    {
        string name = BlobName(digest);
        byte[] bytes = (
            await ReadFilesAsync(path, n => n == name, max, ct).ConfigureAwait(false)
        ).GetValueOrDefault(name)
            ?? throw new ImagePipelineException($"{what} is missing blob {digest}.");
        if (Digest.Of(bytes) != digest)
            throw new ImagePipelineException(
                $"{what}: blob {digest} does not match its digest. The archive is corrupt."
            );
        return bytes;
    }

    /// <summary>Copy the named files into the blob store, following symlinks between entries (old `docker save` shares layers that way).</summary>
    async Task<Dictionary<string, string>> CopyToStoreAsync(
        string path,
        IReadOnlyList<string> names,
        string what,
        CancellationToken ct
    )
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        HashSet<string> pending = new(names, StringComparer.Ordinal);
        Dictionary<string, List<string>> aliases = new(StringComparer.Ordinal); // target -> names linking to it
        long total = 0;

        for (int round = 0; pending.Count > 0; round++)
        {
            if (round > 8)
                throw new ImagePipelineException($"{what}: too many symlinks between layer files.");
            Dictionary<string, string> links = new(StringComparer.Ordinal);
            FileStream file = File.OpenRead(path);
            await using ConfiguredAsyncDisposable fileScope = file.ConfigureAwait(false);
            TarReader tar = new(file);
            await using ConfiguredAsyncDisposable tarScope = tar.ConfigureAwait(false);
            TarEntry? e;
            while (
                (e = await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false))
                    is not null
            )
            {
                string n = Normalize(e.Name);
                if (!pending.Contains(n))
                    continue;
                if (e.EntryType == TarEntryType.SymbolicLink)
                {
                    links[n] = ResolveLink(n, e.LinkName);
                    continue;
                }
                if (e.DataStream is null)
                    throw new ImagePipelineException($"{what}: '{n}' is not a regular file.");
                total += e.Length;
                if (total > limits.MaxTotalBytes)
                    throw new ImagePipelineException(
                        $"{what} is larger than the limit of {limits.MaxTotalBytes} bytes."
                    );
                string stored;
                if (
                    n.StartsWith("blobs/sha256/", StringComparison.Ordinal)
                    && Digest.TryParse("sha256:" + n[13..], out Digest d)
                )
                    stored = await store
                        .PutAsync(e.DataStream, d, e.Length, limits.MaxTotalBytes, ct)
                        .ConfigureAwait(false);
                else
                    stored = (
                        await store
                            .PutUnknownAsync(e.DataStream, limits.MaxTotalBytes, ct)
                            .ConfigureAwait(false)
                    ).Path;
                Complete(n, stored);
            }
            if (pending.Count == 0)
                break;
            if (links.Count == 0)
                throw new ImagePipelineException(
                    $"{what} is missing layer files: {string.Join(", ", pending.Take(5))}."
                );
            foreach ((string? from, string? to) in links)
            {
                pending.Remove(from);
                if (result.TryGetValue(to, out string? already))
                {
                    Complete(from, already);
                    continue;
                }
                if (!aliases.TryGetValue(to, out List<string>? list))
                    aliases[to] = list = [];
                list.Add(from);
                pending.Add(to);
            }
        }
        return result;

        void Complete(string n, string stored)
        {
            result[n] = stored;
            pending.Remove(n);
            if (aliases.Remove(n, out List<string>? froms))
                foreach (string f in froms)
                    Complete(f, stored);
        }
    }

    static string ResolveLink(string from, string target)
    {
        string dir = Path.GetDirectoryName(from.Replace('/', Path.DirectorySeparatorChar))
            ?.Replace(Path.DirectorySeparatorChar, '/')
            ?? "";
        List<string> parts = [.. dir.Split('/', StringSplitOptions.RemoveEmptyEntries)];
        foreach (string p in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p == ".")
                continue;
            if (p == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(p);
        }
        return string.Join('/', parts);
    }

    /// <summary>Read small files whose normalized name matches, into memory.</summary>
    static async Task<Dictionary<string, byte[]>> ReadFilesAsync(
        string path,
        Func<string, bool> match,
        long max,
        CancellationToken ct
    )
    {
        Dictionary<string, byte[]> result = new(StringComparer.Ordinal);
        FileStream file = File.OpenRead(path);
        await using ConfiguredAsyncDisposable fileScope = file.ConfigureAwait(false);
        TarReader tar = new(file);
        await using ConfiguredAsyncDisposable tarScope = tar.ConfigureAwait(false);
        TarEntry? e;
        while (
            (e = await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false)) is not null
        )
        {
            string n = Normalize(e.Name);
            if (!match(n) || e.DataStream is null)
                continue;
            if (e.Length > max)
                throw new ImagePipelineException(
                    $"'{n}' in the archive is larger than {max} bytes."
                );
            byte[] buf = new byte[e.Length];
            await e.DataStream.ReadExactlyAsync(buf, ct).ConfigureAwait(false);
            result[n] = buf;
        }
        return result;
    }

    static string Normalize(string name)
    {
        string n = name.Replace('\\', '/');
        while (n.StartsWith("./", StringComparison.Ordinal))
            n = n[2..];
        return n.TrimStart('/');
    }
}
