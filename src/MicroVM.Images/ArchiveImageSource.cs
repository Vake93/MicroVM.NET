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
        catch (Exception e)
            when (e
                    is InvalidDataException
                        or FormatException
                        or OverflowException
                        or NotSupportedException // entry types TarReader can't read, such as GNU sparse files
            )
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
        (string name, string configPath, List<string> layers) = ParseDockerManifest(
            manifestJson,
            what
        );
        string configName = Normalize(configPath);
        byte[] configBytes = (
            await ReadFilesAsync(path, n => n == configName, limits.MaxConfigBytes, ct)
                .ConfigureAwait(false)
        ).GetValueOrDefault(configName)
            ?? throw new ImagePipelineException(
                $"{what} is missing its config file '{configName}'."
            );
        Digest configDigest = Digest.Of(configBytes);
        CheckNameMatchesDigest(configName, configDigest, what);
        await StoreConfigAsync(configBytes, configDigest, ct).ConfigureAwait(false);
        ImageConfigFile config = Json.Parse(
            configBytes,
            OciJsonContext.Default.ImageConfigFile,
            $"config of {name}"
        );
        HostPlatform.CheckConfig(config, want, name);

        Digest[] diffIds = ResolvedImage.ParseDiffIds(config, layers.Count, name);
        string[] layerNames = [.. layers.Select(Normalize)];
        return new ResolvedImage(
            name,
            configDigest,
            config,
            diffIds,
            new Blobs(this, path, layerNames, what)
        );
    }

    /// <summary>The one image manifest.json lists: its name (first tag, else the archive's), config and layer files.</summary>
    (string Name, string Config, List<string> Layers) ParseDockerManifest(byte[] json, string what)
    {
        List<DockerSaveManifestEntry> entries = Json.Parse(
            json,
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
        return (name, entry.Config, entry.Layers);
    }

    async Task<ResolvedImage> LoadOciLayoutAsync(
        string path,
        string what,
        byte[] indexJson,
        Platform want,
        CancellationToken ct
    )
    {
        (Digest manifestDigest, Descriptor configDescriptor, List<Descriptor> layerDescriptors) =
            await FindOciManifestAsync(path, what, indexJson, want, ct).ConfigureAwait(false);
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
        await StoreConfigAsync(configBytes, configDigest, ct).ConfigureAwait(false);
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

    /// <summary>Follows index.json through any nested indexes to the manifest for the host.</summary>
    async Task<(Digest Digest, Descriptor Config, List<Descriptor> Layers)> FindOciManifestAsync(
        string path,
        string what,
        byte[] indexJson,
        Platform want,
        CancellationToken ct
    )
    {
        ManifestDocument doc = ManifestDocument.Parse(indexJson, $"index.json in {what}");
        Digest digest = Digest.Of(indexJson);
        for (int depth = 0; ; depth++)
        {
            if (depth > 4)
                throw new ImagePipelineException($"{what}: image indexes are nested too deeply.");
            if (doc.Config is { } config && doc.Layers is { } layers)
                return (digest, config, layers);
            List<Descriptor> manifests = doc.Manifests ?? [];
            if (manifests.Count == 0)
                throw new ImagePipelineException($"{what} contains no images.");
            Descriptor chosen =
                manifests.Count == 1 && manifests[0].Platform is null
                    ? manifests[0]
                    : HostPlatform.Select(doc, want, what);
            digest = Digest.Parse(chosen.Digest);
            byte[] bytes = await ReadBlobAsync(path, digest, limits.MaxManifestBytes, what, ct)
                .ConfigureAwait(false);
            doc = ManifestDocument.Parse(bytes, $"manifest {digest} in {what}");
        }
    }

    async Task StoreConfigAsync(byte[] bytes, Digest digest, CancellationToken ct)
    {
        using MemoryStream ms = new(bytes, writable: false);
        await store.PutAsync(ms, digest, bytes.Length, bytes.Length, ct).ConfigureAwait(false);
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
        LayerFiles files = new(names);
        long total = 0;

        for (int round = 0; !files.AllStored; round++)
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
                if (!files.IsPending(n))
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
                string stored = await PutLayerAsync(n, e.DataStream, e.Length, ct)
                    .ConfigureAwait(false);
                files.Complete(n, stored);
            }
            if (files.AllStored)
                break;
            if (links.Count == 0)
                throw new ImagePipelineException(
                    $"{what} is missing layer files: {string.Join(", ", files.Pending.Take(5))}."
                );
            files.Follow(links);
        }
        return files.Stored;
    }

    /// <summary>Stores one layer file, checking it against the digest in its name when it has one.</summary>
    async Task<string> PutLayerAsync(string name, Stream data, long length, CancellationToken ct)
    {
        if (
            name.StartsWith("blobs/sha256/", StringComparison.Ordinal)
            && Digest.TryParse("sha256:" + name[13..], out Digest d)
        )
            return await store
                .PutAsync(data, d, length, limits.MaxTotalBytes, ct)
                .ConfigureAwait(false);
        return (
            await store.PutUnknownAsync(data, limits.MaxTotalBytes, ct).ConfigureAwait(false)
        ).Path;
    }

    /// <summary>Which layer files are still to be stored, following symlinks to the entries they name.</summary>
    sealed class LayerFiles(IEnumerable<string> names)
    {
        readonly HashSet<string> _pending = new(names, StringComparer.Ordinal);
        readonly Dictionary<string, List<string>> _aliases = new(StringComparer.Ordinal); // target -> names linking to it

        /// <summary>Where each stored name is in the blob store.</summary>
        public Dictionary<string, string> Stored { get; } = new(StringComparer.Ordinal);

        public IEnumerable<string> Pending => _pending;

        public bool AllStored => _pending.Count == 0;

        public bool IsPending(string name) => _pending.Contains(name);

        public void Complete(string name, string stored)
        {
            Stored[name] = stored;
            _pending.Remove(name);
            if (_aliases.Remove(name, out List<string>? froms))
                foreach (string from in froms)
                    Complete(from, stored);
        }

        /// <summary>Waits for each link's target instead of the link.</summary>
        public void Follow(Dictionary<string, string> links)
        {
            foreach ((string from, string to) in links)
            {
                _pending.Remove(from);
                if (Stored.TryGetValue(to, out string? already))
                {
                    Complete(from, already);
                    continue;
                }
                if (!_aliases.TryGetValue(to, out List<string>? list))
                    _aliases[to] = list = [];
                list.Add(from);
                _pending.Add(to);
            }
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
