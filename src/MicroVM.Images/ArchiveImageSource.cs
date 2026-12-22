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
                e.RepoTags is { Count: > 0 } t ? string.Join(" ", t) : "(untagged)"
            );
            throw new ImagePipelineException(
                $"{what} contains {entries.Count} images ({string.Join("; ", tags)}). Save one image per archive."
            );
        }
        DockerSaveManifestEntry entry = entries[0];
        if (entry.Config is null || entry.Layers is null)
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

        List<string> diffIds = config.RootFs?.DiffIds ?? [];
        if (diffIds.Count != entry.Layers.Count)
            throw new ImagePipelineException(
                $"{name}: the config lists {diffIds.Count} layer diff IDs but manifest.json has {entry.Layers.Count} layers."
            );

        string[] layerNames = [.. entry.Layers.Select(Normalize)];
        Dictionary<string, string> stored = await CopyToStoreAsync(path, layerNames, what, ct)
            .ConfigureAwait(false);
        LayerBlob[] layers =
        [
            .. layerNames.Select((n, i) => new LayerBlob(stored[n], Digest.Parse(diffIds[i]))),
        ];
        return new ResolvedImage(name, configDigest, config, layers);
    }

    async Task<ResolvedImage> LoadOciLayoutAsync(
        string path,
        string what,
        byte[] indexJson,
        Platform want,
        CancellationToken ct
    )
    {
        ManifestDocument doc = Json.Parse(
            indexJson,
            OciJsonContext.Default.ManifestDocument,
            $"index.json in {what}"
        );
        Digest manifestDigest = default;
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
            doc = Json.Parse(
                manifestBytes,
                OciJsonContext.Default.ManifestDocument,
                $"manifest {manifestDigest} in {what}"
            );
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

        List<string> diffIds = config.RootFs?.DiffIds ?? [];
        if (diffIds.Count != layerDescriptors.Count)
            throw new ImagePipelineException(
                $"{what}: the config lists {diffIds.Count} layer diff IDs but the manifest has {layerDescriptors.Count} layers."
            );

        string[] names = [.. layerDescriptors.Select(l => BlobName(Digest.Parse(l.Digest)))];
        Dictionary<string, string> stored = await CopyToStoreAsync(path, names, what, ct)
            .ConfigureAwait(false);
        LayerBlob[] layers =
        [
            .. names.Select((n, i) => new LayerBlob(stored[n], Digest.Parse(diffIds[i]))),
        ];
        return new ResolvedImage(what, manifestDigest, config, layers);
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

    /// <summary>Copy the named files into the blob store. Follows symlinks between entries, as old `docker save` uses them for shared layers.</summary>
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
        try
        {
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
        }
        catch (InvalidDataException ex)
        {
            throw new ImagePipelineException(
                $"'{Path.GetFileName(path)}' is not a valid tar archive: {ex.Message}",
                ex
            );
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
