using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MicroVM.Images;

/// <summary>
/// Connections and anonymous tokens for registries. One lasts as long as the process, so a start by tag costs one
/// request instead of new connections and a new token.
/// </summary>
internal sealed class RegistrySession(HttpClient http)
{
    public static readonly RegistrySession Shared = new(CreateHttpClient());

    public HttpClient Http { get; } = http;

    /// <summary>Tokens by API host and repository. An expired one gets a 401, and is then replaced.</summary>
    public ConcurrentDictionary<string, string> Tokens { get; } = new(StringComparer.Ordinal);

    /// <summary>How long a registry may send nothing, during a request or a download.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    static HttpClient CreateHttpClient() =>
        new(
            new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(30),
            }
        )
        {
            Timeout = Timeout.InfiniteTimeSpan, // blobs can be large; IdleTimeout applies instead
            DefaultRequestHeaders =
            {
                UserAgent = { new ProductInfoHeaderValue("microvm", "0.1") },
            },
        };
}

/// <summary>
/// Pulls images from an OCI distribution registry, anonymously (SPEC D15). With <paramref name="preferCached"/>, a tag
/// that was pulled before isn't looked up again.
/// </summary>
internal sealed class RegistryClient(
    RegistrySession session,
    BlobStore store,
    ImageLimits limits,
    bool preferCached = false
)
{
    /// <summary>Tries for a blob whose download breaks off.</summary>
    const int DownloadAttempts = 3;

    public async Task<ResolvedImage> PullAsync(ImageName name, Platform want, CancellationToken ct)
    {
        string what = name.ToString();
        (ManifestDocument doc, Digest manifestDigest) = await GetPlatformManifestAsync(
                name,
                what,
                want,
                ct
            )
            .ConfigureAwait(false);
        if (doc.Config is null || doc.Layers is null)
            throw new ImagePipelineException(
                $"{what}: the manifest has no config or layers (media type {doc.MediaType ?? "unknown"})."
            );
        if (doc.Layers.Count > limits.MaxLayers)
            throw new ImagePipelineException(
                $"{what} has {doc.Layers.Count} layers; the limit is {limits.MaxLayers}."
            );

        Digest configDigest = Digest.Parse(doc.Config.Digest);
        ImageConfigFile config = await GetConfigAsync(name, configDigest, doc.Config.Size, what, ct)
            .ConfigureAwait(false);
        HostPlatform.CheckConfig(config, want, what);
        Digest[] diffIds = ResolvedImage.ParseDiffIds(config, doc.Layers.Count, what);
        CheckLayers(doc.Layers, what);
        return new ResolvedImage(
            what,
            manifestDigest,
            config,
            diffIds,
            new Blobs(this, name, doc.Layers)
        );
    }

    /// <summary>The image manifest the name leads to: its own, or the host platform's from an index.</summary>
    async Task<(ManifestDocument Doc, Digest Digest)> GetPlatformManifestAsync(
        ImageName name,
        string what,
        Platform want,
        CancellationToken ct
    )
    {
        (byte[] bytes, Digest digest) = await GetManifestOrCachedAsync(name, what, ct)
            .ConfigureAwait(false);
        ManifestDocument doc = ManifestDocument.Parse(bytes, $"manifest of {what}");
        if (!IsIndex(doc))
            return (doc, digest);

        Descriptor chosen = HostPlatform.Select(doc, want, what);
        digest = Digest.Parse(chosen.Digest);
        bytes = await GetManifestByDigestAsync(name, digest, ct).ConfigureAwait(false);
        doc = ManifestDocument.Parse(bytes, $"manifest of {what}");
        if (IsIndex(doc))
            throw new ImagePipelineException($"{what}: nested image indexes are not supported.");
        return (doc, digest);
    }

    async Task<ImageConfigFile> GetConfigAsync(
        ImageName name,
        Digest digest,
        long size,
        string what,
        CancellationToken ct
    )
    {
        await FetchBlobAsync(name, digest, size, limits.MaxConfigBytes, ct).ConfigureAwait(false);
        byte[] bytes = await store
            .ReadAsync(digest, limits.MaxConfigBytes, $"config of {what}", ct)
            .ConfigureAwait(false);
        return Json.Parse(bytes, OciJsonContext.Default.ImageConfigFile, $"config of {what}");
    }

    /// <summary>Rejects, before any layer is downloaded, bad digests or sizes, and layers too large together.</summary>
    void CheckLayers(List<Descriptor> layers, string what)
    {
        long total = 0;
        foreach (Descriptor layer in layers)
        {
            _ = Digest.Parse(layer.Digest);
            if (layer.Size < 0)
                throw new ImagePipelineException($"{what}: a layer has a negative size.");
            if (layer.Size > limits.MaxTotalBytes - total)
                throw new ImagePipelineException(
                    $"{what} is larger than the limit of {limits.MaxTotalBytes} bytes."
                );
            total += layer.Size;
        }
    }

    sealed class Blobs(RegistryClient client, ImageName name, List<Descriptor> layers) : ILayerBlobs
    {
        public Task<string> FetchAsync(int index, CancellationToken ct) =>
            client.FetchBlobAsync(
                name,
                Digest.Parse(layers[index].Digest),
                layers[index].Size,
                client.MaxTotalBytes,
                ct
            );
    }

    long MaxTotalBytes => limits.MaxTotalBytes;

    static bool IsIndex(ManifestDocument d) =>
        MediaTypes.IsIndex(d.MediaType)
        || (d.MediaType is null && d.Manifests is not null && d.Config is null);

    /// <summary>
    /// Unless the cached answer is preferred, a tag is looked up each time, HEAD first (Docker Hub counts only GETs
    /// against its pull limit). If the registry is unreachable or failing, a cached manifest is used.
    /// </summary>
    async Task<(byte[] Bytes, Digest Digest)> GetManifestOrCachedAsync(
        ImageName name,
        string what,
        CancellationToken ct
    )
    {
        if (name.Digest is { } pinned)
            return (await GetManifestByDigestAsync(name, pinned, ct).ConfigureAwait(false), pinned);

        string refFile = Path.Combine(
            store.Root,
            "refs",
            Digest.Of(Encoding.UTF8.GetBytes(name.ToString())).Hex
        );
        if (preferCached && TryReadCachedRef(refFile, out Digest known))
            return (await ReadManifestAsync(known, what, ct).ConfigureAwait(false), known);
        try
        {
            if (
                await HeadManifestDigestAsync(name, name.Reference, ct).ConfigureAwait(false)
                    is { } current
                && store.Has(current)
            )
            {
                await SaveRefAsync(refFile, current, ct).ConfigureAwait(false);
                return (await ReadManifestAsync(current, what, ct).ConfigureAwait(false), current);
            }
            byte[] bytes = await GetManifestBytesAsync(name, name.Reference, ct)
                .ConfigureAwait(false);
            Digest digest = Digest.Of(bytes);
            await SaveBlobAsync(bytes, digest, ct).ConfigureAwait(false);
            await SaveRefAsync(refFile, digest, ct).ConfigureAwait(false);
            return (bytes, digest);
        }
        catch (RegistryUnavailableException e) when (TryReadCachedRef(refFile, out Digest cached))
        {
            Trace.TraceWarning(
                $"microvm: the registry is unavailable for {what} ({e.Message}); using the cached image {cached}."
            );
            return (await ReadManifestAsync(cached, what, ct).ConfigureAwait(false), cached);
        }
    }

    Task<byte[]> ReadManifestAsync(Digest digest, string what, CancellationToken ct) =>
        store.ReadAsync(digest, limits.MaxManifestBytes, $"manifest of {what}", ct);

    /// <summary>Remembers what the tag points to, for when the registry can't be reached. Not worth failing a start for.</summary>
    async Task SaveRefAsync(string refFile, Digest digest, CancellationToken ct)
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
    async Task<Digest?> HeadManifestDigestAsync(
        ImageName name,
        string reference,
        CancellationToken ct
    )
    {
        Uri uri = new(
            $"{Scheme(name)}://{name.ApiHost}/v2/{name.Repository}/manifests/{reference}"
        );
        using HttpResponseMessage response = await SendAsync(
                name,
                () =>
                {
                    HttpRequestMessage r = new(HttpMethod.Head, uri);
                    r.Headers.TryAddWithoutValidation("Accept", MediaTypes.ManifestAccept);
                    return r;
                },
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

    static bool IsUnavailable(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    bool TryReadCachedRef(string refFile, out Digest digest)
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

    async Task<byte[]> GetManifestByDigestAsync(ImageName name, Digest digest, CancellationToken ct)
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
        await SaveBlobAsync(bytes, digest, ct).ConfigureAwait(false);
        return bytes;
    }

    async Task SaveBlobAsync(byte[] bytes, Digest digest, CancellationToken ct)
    {
        using MemoryStream ms = new(bytes, writable: false);
        await store.PutAsync(ms, digest, bytes.Length, bytes.Length, ct).ConfigureAwait(false);
    }

    async Task<byte[]> GetManifestBytesAsync(ImageName name, string reference, CancellationToken ct)
    {
        Uri uri = new(
            $"{Scheme(name)}://{name.ApiHost}/v2/{name.Repository}/manifests/{reference}"
        );
        using HttpResponseMessage response = await SendAsync(
                name,
                () =>
                {
                    HttpRequestMessage r = new(HttpMethod.Get, uri);
                    r.Headers.TryAddWithoutValidation("Accept", MediaTypes.ManifestAccept);
                    return r;
                },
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

    async Task<string> FetchBlobAsync(
        ImageName name,
        Digest digest,
        long size,
        long max,
        CancellationToken ct
    )
    {
        if (store.Has(digest))
            return store.BlobPath(digest);
        if (size > max)
            throw new ImagePipelineException(
                $"{name}: blob {digest} is {size} bytes, over the limit of {max}."
            );
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await DownloadBlobAsync(name, digest, size, max, ct).ConfigureAwait(false);
            }
            catch (RegistryUnavailableException e) when (attempt < DownloadAttempts)
            {
                Trace.TraceWarning($"microvm: {e.Message} Trying again.");
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    async Task<string> DownloadBlobAsync(
        ImageName name,
        Digest digest,
        long size,
        long max,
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
        Stream body = await OpenBodyAsync(response, $"blob {digest} of {name}", ct, onRead: bytes =>
                ImageMetrics.Downloaded(uri, bytes)
            )
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable bodyScope = body.ConfigureAwait(false);
        return await store.PutAsync(body, digest, size, max, ct).ConfigureAwait(false);
    }

    static string Scheme(ImageName name) => IsLoopbackRegistry(name.Registry) ? "http" : "https";

    /// <summary>
    /// Plain HTTP only for a registry on this machine: its host, without the port, is localhost or a loopback address.
    /// A name like <c>localhost-mirror.example.com</c> is a remote host and uses HTTPS.
    /// </summary>
    internal static bool IsLoopbackRegistry(string registry) =>
        Uri.TryCreate("http://" + registry, UriKind.Absolute, out Uri? uri)
        && uri.IsLoopback
        && uri.PathAndQuery == "/"
        && uri.UserInfo.Length == 0;

    /// <summary>Send, and on a 401 with a Bearer challenge, get an anonymous token and retry once.</summary>
    async Task<HttpResponseMessage> SendAsync(
        ImageName name,
        Func<HttpRequestMessage> make,
        CancellationToken ct
    )
    {
        string key = $"{name.ApiHost}/{name.Repository}";
        HttpRequestMessage request = make();
        if (session.Tokens.TryGetValue(key, out string? token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response = await SendOnceAsync(name, request, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        AuthenticationHeaderValue? challenge = response.Headers.WwwAuthenticate.FirstOrDefault(h =>
            h.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
        );
        response.Dispose();
        if (challenge?.Parameter is null)
            throw new ImagePipelineException(
                $"Registry {name.Registry} requires authentication for {name}. Only anonymous pulls are supported; load private images from a `docker save` file instead."
            );
        token = await GetTokenAsync(name, challenge.Parameter, ct).ConfigureAwait(false);
        session.Tokens[key] = token;
        request = make();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        response = await SendOnceAsync(name, request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw new ImagePipelineException(
                $"Registry {name.Registry} refused anonymous access to {name}. The image may be private or not exist. Private images can be loaded from a `docker save` file."
            );
        }
        return response;
    }

    /// <summary>Returns once the headers are in. Bodies are read through <see cref="OpenBodyAsync"/>, with a size limit.</summary>
    async Task<HttpResponseMessage> SendOnceAsync(
        ImageName name,
        HttpRequestMessage request,
        CancellationToken ct
    )
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(session.IdleTimeout);
        try
        {
            return await session
                .Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new RegistryUnavailableException(
                $"Could not reach the registry for {name}: {e.Message}",
                e
            );
        }
        // Ours, or the handler's own connect timeout.
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new RegistryUnavailableException(
                $"Could not reach the registry for {name}: it did not answer in time.",
                e
            );
        }
    }

    async Task<Stream> OpenBodyAsync(
        HttpResponseMessage response,
        string what,
        CancellationToken ct,
        Action<int>? onRead = null
    ) =>
        new RegistryBody(
            await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),
            what,
            session.IdleTimeout,
            onRead
        );

    async Task<string> GetTokenAsync(ImageName name, string challenge, CancellationToken ct)
    {
        Uri uri = TokenUri(name, challenge);
        using HttpResponseMessage response = await SendOnceAsync(
                name,
                new HttpRequestMessage(HttpMethod.Get, uri),
                ct
            )
            .ConfigureAwait(false);
        // The registry chose this address, so a reply from another host could be anything the host can reach. Don't
        // pass it on in a message.
        bool sameHost = uri.Authority.Equals(name.ApiHost, StringComparison.OrdinalIgnoreCase);
        await EnsureSuccessAsync(response, name, "auth token", ct, withBody: sameHost)
            .ConfigureAwait(false);
        Stream body = await OpenBodyAsync(response, $"auth token for {name}", ct)
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable bodyScope = body.ConfigureAwait(false);
        byte[] bytes = await ReadCappedAsync(body, 1 << 20, "auth token", ct).ConfigureAwait(false);
        return FindToken(bytes)
            ?? throw new ImagePipelineException(
                $"Registry {name.Registry} returned no usable auth token."
            );
    }

    /// <summary>The address a Bearer challenge asks for a token at, with its service and scope.</summary>
    static Uri TokenUri(ImageName name, string challenge)
    {
        Dictionary<string, string> p = ParseChallenge(challenge);
        if (
            !p.TryGetValue("realm", out string? realm)
            || !Uri.TryCreate(realm, UriKind.Absolute, out Uri? realmUri)
            || (realmUri.Scheme != Uri.UriSchemeHttps && Scheme(name) == "https")
        )
            throw new ImagePipelineException(
                $"Registry {name.Registry} sent an invalid authentication challenge."
            );
        StringBuilder query = new();
        if (p.TryGetValue("service", out string? service))
            query.Append("service=").Append(Uri.EscapeDataString(service));
        string scope = p.TryGetValue("scope", out string? s)
            ? s
            : $"repository:{name.Repository}:pull";
        query
            .Append(query.Length > 0 ? "&" : "")
            .Append("scope=")
            .Append(Uri.EscapeDataString(scope));
        return new UriBuilder(realmUri) { Query = query.ToString() }.Uri;
    }

    /// <summary>The token in a token reply, or null if it has none that can go in a header.</summary>
    static string? FindToken(byte[] reply)
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(reply);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
                foreach (string field in new[] { "token", "access_token" })
                    if (
                        json.RootElement.TryGetProperty(field, out JsonElement t)
                        && t.ValueKind == JsonValueKind.String
                        && t.GetString() is { Length: > 0 } value
                        && !value.Any(char.IsControl)
                    )
                        return value;
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>Parse `realm="...",service="...",scope="..."`. Quoted values may contain commas.</summary>
    internal static Dictionary<string, string> ParseChallenge(string s)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (s[i] == ',' || s[i] == ' '))
                i++;
            int eq = s.IndexOf('=', i);
            if (eq < 0)
                break;
            string key = s[i..eq].Trim();
            i = eq + 1;
            string value;
            if (i < s.Length && s[i] == '"')
            {
                int end = s.IndexOf('"', i + 1);
                if (end < 0)
                    end = s.Length;
                value = s[(i + 1)..end];
                i = Math.Min(end + 1, s.Length);
            }
            else
            {
                int end = s.IndexOf(',', i);
                if (end < 0)
                    end = s.Length;
                value = s[i..end].Trim();
                i = end;
            }
            result[key] = value;
        }
        return result;
    }

    async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        ImageName name,
        string what,
        CancellationToken ct,
        bool withBody = true
    )
    {
        if (response.IsSuccessStatusCode)
            return;
        string detail = "";
        if (withBody)
            try
            {
                Stream body = await OpenBodyAsync(response, what, ct).ConfigureAwait(false);
                await using ConfiguredAsyncDisposable bodyScope = body.ConfigureAwait(false);
                detail = Encoding.UTF8.GetString(
                    await ReadCappedAsync(body, 4096, what, ct, truncate: true)
                        .ConfigureAwait(false)
                );
            }
            catch (Exception e)
                when (e is IOException or HttpRequestException or ImagePipelineException) { }
        string message =
            $"Registry {name.Registry} returned {(int)response.StatusCode} {response.ReasonPhrase} for the {what} of {name}. {detail}".Trim();
        throw IsUnavailable(response.StatusCode)
            ? new RegistryUnavailableException(message)
            : new ImagePipelineException(message);
    }

    static async Task<byte[]> ReadCappedAsync(
        Stream s,
        long max,
        string what,
        CancellationToken ct,
        bool truncate = false
    )
    {
        using MemoryStream ms = new();
        byte[] buf = new byte[16384];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > max)
            {
                if (truncate)
                {
                    ms.Write(buf, 0, (int)(max - ms.Length));
                    break;
                }
                throw new ImagePipelineException($"The {what} is larger than {max} bytes.");
            }
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// A response body. A connection that breaks off, or sends nothing for <paramref name="idle"/>, throws
    /// <see cref="RegistryUnavailableException"/> naming <paramref name="what"/>.
    /// </summary>
    sealed class RegistryBody(Stream inner, string what, TimeSpan idle, Action<int>? onRead)
        : Stream
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            timeout.CancelAfter(idle);
            try
            {
                int read = await inner.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                onRead?.Invoke(read);
                return read;
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RegistryUnavailableException(
                    $"The download of the {what} stalled: nothing arrived for {idle.TotalSeconds:F0} s.",
                    e
                );
            }
            catch (Exception e) when (e is IOException or HttpRequestException)
            {
                throw new RegistryUnavailableException(
                    $"The download of the {what} broke off: {e.Message}",
                    e
                );
            }
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
