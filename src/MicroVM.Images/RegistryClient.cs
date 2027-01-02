using System.Diagnostics;
using System.Net;

namespace MicroVM.Images;

/// <summary>
/// Pulls images from an OCI distribution registry. With <paramref name="preferCached"/>, a tag that was pulled before
/// isn't looked up again. <paramref name="login"/> is used only for images in its own registry, once that asks for it.
/// </summary>
internal sealed partial class RegistryClient(
    RegistrySession session,
    BlobStore store,
    ImageLimits limits,
    bool preferCached = false,
    RegistryLogin? login = null
)
{
    /// <summary>Tries for a blob whose download breaks off.</summary>
    private const int DownloadAttempts = 3;

    private long MaxTotalBytes => limits.MaxTotalBytes;

    public async Task<ResolvedImage> PullAsync(ImageName name, Platform want, CancellationToken ct)
    {
        string what = name.ToString();
        (byte[] bytes, Digest named, bool isNews) = await GetManifestOrCachedAsync(name, what, ct)
            .ConfigureAwait(false);
        (ManifestDocument doc, Digest manifestDigest) = await GetPlatformManifestAsync(
                name,
                bytes,
                named,
                what,
                want,
                ct
            )
            .ConfigureAwait(false);
        if (doc.Config is null || doc.Layers is null)
            throw new ImagePipelineException(
                $"{what}: the manifest has no config or layers (media type {doc.MediaType ?? "unknown"})."
            );
        limits.CheckLayerCount(doc.Layers.Count, what);

        Digest configDigest = Digest.Parse(doc.Config.Digest);
        ImageConfigFile config = await GetConfigAsync(name, configDigest, doc.Config.Size, what, ct)
            .ConfigureAwait(false);
        OciPlatform.CheckConfig(config, want, what);
        Digest[] diffIds = ResolvedImage.ParseDiffIds(config, doc.Layers.Count, what);
        CheckLayers(doc.Layers, what);
        ResolvedImage image = new(
            what,
            manifestDigest,
            config,
            diffIds,
            new Blobs(this, name, doc.Layers)
        );
        return isNews
            ? image with
            {
                RecordTagAsync = recordCt => SaveRefAsync(RefFile(name), named, recordCt),
            }
            : image;
    }

    /// <summary>Whether the tag led to an image that was completely downloaded.</summary>
    public bool HasCachedTag(ImageName name) =>
        name.Digest is null && TryReadCachedRef(RefFile(name), out _);

    private static bool IsIndex(ManifestDocument d) =>
        MediaTypes.IsIndex(d.MediaType)
        || (d.MediaType is null && d.Manifests is not null && d.Config is null);

    /// <summary>The image manifest a manifest leads to: itself, or the host platform's if it's an index.</summary>
    private async Task<(ManifestDocument Doc, Digest Digest)> GetPlatformManifestAsync(
        ImageName name,
        byte[] bytes,
        Digest digest,
        string what,
        Platform want,
        CancellationToken ct
    )
    {
        ManifestDocument doc = ManifestDocument.Parse(bytes, $"manifest of {what}");
        if (!IsIndex(doc))
            return (doc, digest);

        Descriptor chosen = OciPlatform.Select(doc, want, what);
        digest = Digest.Parse(chosen.Digest);
        bytes = await GetManifestByDigestAsync(name, digest, ct).ConfigureAwait(false);
        doc = ManifestDocument.Parse(bytes, $"manifest of {what}");
        if (IsIndex(doc))
            throw new ImagePipelineException($"{what}: nested image indexes are not supported.");
        return (doc, digest);
    }

    private async Task<ImageConfigFile> GetConfigAsync(
        ImageName name,
        Digest digest,
        long size,
        string what,
        CancellationToken ct
    )
    {
        await FetchBlobAsync(name, digest, size, limits.MaxConfigBytes, onDownloaded: null, ct)
            .ConfigureAwait(false);
        byte[] bytes = await store
            .ReadAsync(digest, limits.MaxConfigBytes, $"config of {what}", ct)
            .ConfigureAwait(false);
        return Json.Parse(bytes, OciJsonContext.Default.ImageConfigFile, $"config of {what}");
    }

    /// <summary>Rejects, before any layer is downloaded, bad digests or sizes, and layers too large together.</summary>
    private void CheckLayers(List<Descriptor> layers, string what)
    {
        long total = 0;
        foreach (Descriptor layer in layers)
        {
            _ = Digest.Parse(layer.Digest);
            if (layer.Size < 0)
                throw new ImagePipelineException($"{what}: a layer has a negative size.");
            if (layer.Size > limits.MaxTotalBytes - total)
                throw limits.TooLarge(what);
            total += layer.Size;
        }
    }

    private bool IsStored(Digest digest) => store.Has(digest);

    /// <summary>
    /// Unless the cached answer is preferred, a tag is looked up each time, HEAD first (Docker Hub counts only GETs
    /// against its pull limit). If the registry is unreachable or failing, a cached manifest is used.
    /// IsNews: the registry answered for a tag, and that is still to be recorded.
    /// </summary>
    private async Task<(byte[] Bytes, Digest Digest, bool IsNews)> GetManifestOrCachedAsync(
        ImageName name,
        string what,
        CancellationToken ct
    )
    {
        if (name.Digest is { } pinned)
            return (
                await GetManifestByDigestAsync(name, pinned, ct).ConfigureAwait(false),
                pinned,
                false
            );

        string refFile = RefFile(name);
        if (preferCached && TryReadCachedRef(refFile, out Digest known))
            return (await ReadManifestAsync(known, what, ct).ConfigureAwait(false), known, false);
        try
        {
            if (
                await HeadManifestDigestAsync(name, name.Reference, ct).ConfigureAwait(false)
                    is { } current
                && store.Has(current)
            )
                return (
                    await ReadManifestAsync(current, what, ct).ConfigureAwait(false),
                    current,
                    true
                );
            byte[] bytes = await GetManifestBytesAsync(name, name.Reference, ct)
                .ConfigureAwait(false);
            Digest digest = Digest.Of(bytes);
            await store.PutBytesAsync(bytes, digest, ct).ConfigureAwait(false);
            return (bytes, digest, true);
        }
        catch (RegistryUnavailableException e) when (TryReadCachedRef(refFile, out Digest cached))
        {
            Trace.TraceWarning(
                $"microvm: the registry is unavailable for {what} ({e.Message}); using the cached image {cached}."
            );
            return (await ReadManifestAsync(cached, what, ct).ConfigureAwait(false), cached, false);
        }
    }

    /// <summary>The file that remembers what a tag leads to.</summary>
    private string RefFile(ImageName name) =>
        Path.Combine(store.Root, "refs", Digest.Of(Encoding.UTF8.GetBytes(name.ToString())).Hex);

    private Task<byte[]> ReadManifestAsync(Digest digest, string what, CancellationToken ct) =>
        store.ReadAsync(digest, limits.MaxManifestBytes, $"manifest of {what}", ct);

    /// <summary>Remembers what the tag points to, for when the registry can't be reached. Not worth failing a start for.</summary>
    private async Task SaveRefAsync(string refFile, Digest digest, CancellationToken ct)
    {
        try
        {
            await store.WriteTextAsync(refFile, digest.ToString(), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"microvm: could not remember the image tag: {e.Message}");
        }
    }

    /// <summary>The manifest digest the registry reports for a reference, or null if it doesn't say.</summary>
    private async Task<Digest?> HeadManifestDigestAsync(
        ImageName name,
        string reference,
        CancellationToken ct
    )
    {
        using HttpResponseMessage response = await SendManifestAsync(
                HttpMethod.Head,
                name,
                reference,
                ct
            )
            .ConfigureAwait(false);
        if (IsUnavailable(response.StatusCode))
            throw new RegistryUnavailableException(
                $"Registry {name.Registry} returned {(int)response.StatusCode} {response.ReasonPhrase} for the manifest of {name}."
            );
        if (!response.IsSuccessStatusCode)
            return null; // let the GET report it properly
        return
            response.Headers.TryGetValues("Docker-Content-Digest", out IEnumerable<string>? values)
            && Digest.TryParse(values.FirstOrDefault() ?? "", out Digest d)
            ? d
            : null;
    }

    private bool TryReadCachedRef(string refFile, out Digest digest)
    {
        digest = default;
        try
        {
            return File.Exists(refFile)
                && Digest.TryParse(File.ReadAllText(refFile).Trim(), out digest)
                && store.Has(digest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<byte[]> GetManifestByDigestAsync(
        ImageName name,
        Digest digest,
        CancellationToken ct
    )
    {
        if (store.Has(digest))
            return await ReadManifestAsync(digest, name.ToString(), ct).ConfigureAwait(false);
        byte[] bytes = await GetManifestBytesAsync(name, digest.ToString(), ct)
            .ConfigureAwait(false);
        Digest actual = Digest.Of(bytes);
        if (actual != digest)
            throw new ImagePipelineException(
                $"{name}: manifest digest mismatch: expected {digest}, got {actual}."
            );
        await store.PutBytesAsync(bytes, digest, ct).ConfigureAwait(false);
        return bytes;
    }

    private Task<HttpResponseMessage> SendManifestAsync(
        HttpMethod method,
        ImageName name,
        string reference,
        CancellationToken ct
    )
    {
        Uri uri = new(
            $"{Scheme(name)}://{name.ApiHost}/v2/{name.Repository}/manifests/{reference}"
        );
        return SendAsync(
            name,
            () =>
            {
                HttpRequestMessage r = new(method, uri);
                r.Headers.TryAddWithoutValidation("Accept", MediaTypes.ManifestAccept);
                return r;
            },
            ct
        );
    }

    private async Task<byte[]> GetManifestBytesAsync(
        ImageName name,
        string reference,
        CancellationToken ct
    )
    {
        using HttpResponseMessage response = await SendManifestAsync(
                HttpMethod.Get,
                name,
                reference,
                ct
            )
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new ImagePipelineException($"Image {name} was not found in the registry.");
        await EnsureSuccessAsync(response, name, "manifest", ct).ConfigureAwait(false);
        Stream body = await OpenBodyAsync(response, $"manifest of {name}", ct)
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable bodyScope = body.ConfigureAwait(false);
        return await ReadCappedAsync(body, limits.MaxManifestBytes, $"manifest of {name}", ct)
            .ConfigureAwait(false);
    }

    /// <param name="onDownloaded">Gets the bytes that arrived so far, counted anew for each try.</param>
    private async Task<string> FetchBlobAsync(
        ImageName name,
        Digest digest,
        long size,
        long max,
        Action<long>? onDownloaded,
        CancellationToken ct
    )
    {
        if (store.Find(digest, size) is { } stored)
            return stored;
        if (size > max)
            throw new ImagePipelineException(
                $"{name}: blob {digest} is {size} bytes, over the limit of {max}."
            );
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await DownloadBlobAsync(name, digest, size, max, onDownloaded, ct)
                    .ConfigureAwait(false);
            }
            catch (RegistryUnavailableException e) when (attempt < DownloadAttempts)
            {
                Trace.TraceWarning($"microvm: {e.Message} Trying again.");
                await Task.Delay(TimeSpan.FromSeconds(attempt), session.Clock, ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task<string> DownloadBlobAsync(
        ImageName name,
        Digest digest,
        long size,
        long max,
        Action<long>? onDownloaded,
        CancellationToken ct
    )
    {
        Uri uri = new($"{Scheme(name)}://{name.ApiHost}/v2/{name.Repository}/blobs/{digest}");
        using HttpResponseMessage response = await SendAsync(
                name,
                () => new HttpRequestMessage(HttpMethod.Get, uri),
                ct
            )
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, name, $"blob {digest}", ct).ConfigureAwait(false);
        long soFar = 0;
        Stream body = await OpenBodyAsync(response, $"blob {digest} of {name}", ct, onRead: bytes =>
            {
                ImageMetrics.Downloaded(uri, bytes);
                soFar += bytes;
                onDownloaded?.Invoke(soFar);
            })
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable bodyScope = body.ConfigureAwait(false);
        return await store.PutAsync(body, digest, size, max, ct).ConfigureAwait(false);
    }

    private sealed class Blobs(RegistryClient client, ImageName name, List<Descriptor> layers)
        : ILayerBlobs
    {
        public void Expect(ConversionProgress progress)
        {
            foreach (Descriptor layer in layers)
            {
                Digest digest = Digest.Parse(layer.Digest);
                if (!client.IsStored(digest))
                    progress.ExpectDownload(digest, layer.Size);
            }
            progress.Unpacking.Expect(layers.Sum(l => l.Size));
        }

        public async Task<string> FetchAsync(
            int index,
            ConversionProgress? progress,
            CancellationToken ct
        )
        {
            Digest digest = Digest.Parse(layers[index].Digest);
            string path = await client
                .FetchBlobAsync(
                    name,
                    digest,
                    layers[index].Size,
                    client.MaxTotalBytes,
                    soFar => progress?.Downloaded(digest, soFar),
                    ct
                )
                .ConfigureAwait(false);
            progress?.DownloadFinished(digest);
            return path;
        }
    }
}
