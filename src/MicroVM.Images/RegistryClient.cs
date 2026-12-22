using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MicroVM.Images;

/// <summary>Pulls images from an OCI distribution registry, anonymously (SPEC D15).</summary>
internal sealed class RegistryClient(HttpClient http, BlobStore store, ImageLimits limits)
{
    readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);

    public static HttpClient CreateHttpClient() =>
        new(
            new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(30),
            }
        )
        {
            Timeout = Timeout.InfiniteTimeSpan, // blobs can be large; callers cancel
            DefaultRequestHeaders =
            {
                UserAgent = { new ProductInfoHeaderValue("microvm", "0.1") },
            },
        };

    public async Task<ResolvedImage> PullAsync(ImageName name, Platform want, CancellationToken ct)
    {
        string what = name.ToString();
        (byte[]? manifestBytes, Digest manifestDigest) = await GetManifestOrCachedAsync(
                name,
                what,
                ct
            )
            .ConfigureAwait(false);
        ManifestDocument doc = Json.Parse(
            manifestBytes,
            OciJsonContext.Default.ManifestDocument,
            $"manifest of {what}"
        );

        if (IsIndex(doc))
        {
            Descriptor chosen = HostPlatform.Select(doc, want, what);
            Digest digest = Digest.Parse(chosen.Digest);
            manifestBytes = await GetManifestByDigestAsync(name, digest, ct).ConfigureAwait(false);
            manifestDigest = digest;
            doc = Json.Parse(
                manifestBytes,
                OciJsonContext.Default.ManifestDocument,
                $"manifest of {what}"
            );
            if (IsIndex(doc))
                throw new ImagePipelineException(
                    $"{what}: nested image indexes are not supported."
                );
        }
        if (doc.Config is null || doc.Layers is null)
            throw new ImagePipelineException(
                $"{what}: the manifest has no config or layers (media type {doc.MediaType ?? "unknown"})."
            );
        if (doc.Layers.Count > limits.MaxLayers)
            throw new ImagePipelineException(
                $"{what} has {doc.Layers.Count} layers; the limit is {limits.MaxLayers}."
            );

        Digest configDigest = Digest.Parse(doc.Config.Digest);
        string configPath = await FetchBlobAsync(
                name,
                configDigest,
                doc.Config.Size,
                limits.MaxConfigBytes,
                ct
            )
            .ConfigureAwait(false);
        ImageConfigFile config = Json.Parse(
            await File.ReadAllBytesAsync(configPath, ct).ConfigureAwait(false),
            OciJsonContext.Default.ImageConfigFile,
            $"config of {what}"
        );
        HostPlatform.CheckConfig(config, want, what);

        List<string> diffIds = config.RootFs?.DiffIds ?? [];
        if (diffIds.Count != doc.Layers.Count)
            throw new ImagePipelineException(
                $"{what}: the config lists {diffIds.Count} layer diff IDs but the manifest has {doc.Layers.Count} layers."
            );

        long total = 0;
        LayerBlob[] layers = new LayerBlob[doc.Layers.Count];
        for (int i = 0; i < doc.Layers.Count; i++)
        {
            Descriptor layer = doc.Layers[i];
            if (layer.Size < 0)
                throw new ImagePipelineException($"{what}: layer {i} has a negative size.");
            total += layer.Size;
            if (total > limits.MaxTotalBytes)
                throw new ImagePipelineException(
                    $"{what} is larger than the limit of {limits.MaxTotalBytes} bytes."
                );
            string path = await FetchBlobAsync(
                    name,
                    Digest.Parse(layer.Digest),
                    layer.Size,
                    limits.MaxTotalBytes,
                    ct
                )
                .ConfigureAwait(false);
            layers[i] = new LayerBlob(path, Digest.Parse(diffIds[i]));
        }
        return new ResolvedImage(what, manifestDigest, config, layers);
    }

    static bool IsIndex(ManifestDocument d) =>
        MediaTypes.IsIndex(d.MediaType)
        || (d.MediaType is null && d.Manifests is not null && d.Config is null);

    /// <summary>
    /// Resolve the tag (or digest) to a manifest. Tags are re-resolved every time, with a HEAD request first: Docker Hub
    /// counts manifest GETs, not HEADs, against its anonymous pull limit, so an unchanged tag costs no pull. If the
    /// registry is unreachable, rate-limited or failing, and the tag was resolved before, the cached manifest is used.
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
        try
        {
            if (
                await HeadManifestDigestAsync(name, name.Reference, ct).ConfigureAwait(false)
                    is { } current
                && store.Has(current)
            )
            {
                await SaveRefAsync(refFile, current, ct).ConfigureAwait(false);
                return (
                    await File.ReadAllBytesAsync(store.BlobPath(current), ct).ConfigureAwait(false),
                    current
                );
            }
            byte[] bytes = await GetManifestBytesAsync(name, name.Reference, ct)
                .ConfigureAwait(false);
            Digest digest = Digest.Of(bytes);
            await SaveBlobAsync(bytes, digest, ct).ConfigureAwait(false);
            await SaveRefAsync(refFile, digest, ct).ConfigureAwait(false);
            return (bytes, digest);
        }
        catch (Exception e)
            when (e is HttpRequestException or RegistryUnavailableException
                && TryReadCachedRef(refFile, out Digest cached)
            )
        {
            Trace.TraceWarning(
                $"microvm: the registry is unavailable for {what} ({e.Message}); using the cached image {cached}."
            );
            return (
                await File.ReadAllBytesAsync(store.BlobPath(cached), ct).ConfigureAwait(false),
                cached
            );
        }
    }

    async Task SaveRefAsync(string refFile, Digest digest, CancellationToken ct)
    {
        Directory.CreateDirectory(
            Path.GetDirectoryName(refFile)
                ?? throw new ArgumentException($"No directory in '{refFile}'.", nameof(refFile))
        );
        string temp = store.NewTempPath();
        await File.WriteAllTextAsync(temp, digest.ToString(), ct).ConfigureAwait(false);
        File.Move(temp, refFile, overwrite: true);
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
        catch (IOException)
        {
            return false;
        }
    }

    async Task<byte[]> GetManifestByDigestAsync(ImageName name, Digest digest, CancellationToken ct)
    {
        if (store.Has(digest))
            return await File.ReadAllBytesAsync(store.BlobPath(digest), ct).ConfigureAwait(false);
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
        Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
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
        Uri uri = new($"{Scheme(name)}://{name.ApiHost}/v2/{name.Repository}/blobs/{digest}");
        using HttpResponseMessage response = await SendAsync(
                name,
                () => new HttpRequestMessage(HttpMethod.Get, uri),
                ct,
                streamBody: true
            )
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, name, $"blob {digest}", ct).ConfigureAwait(false);
        Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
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
        CancellationToken ct,
        bool streamBody = false
    )
    {
        HttpCompletionOption option = streamBody
            ? HttpCompletionOption.ResponseHeadersRead
            : HttpCompletionOption.ResponseContentRead;
        string key = $"{name.ApiHost}/{name.Repository}";
        HttpRequestMessage request = make();
        if (_tokens.TryGetValue(key, out string? token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response = await http.SendAsync(request, option, ct)
            .ConfigureAwait(false);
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
        _tokens[key] = token;
        request = make();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        response = await http.SendAsync(request, option, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw new ImagePipelineException(
                $"Registry {name.Registry} refused anonymous access to {name}. The image may be private or not exist. Private images can be loaded from a `docker save` file."
            );
        }
        return response;
    }

    async Task<string> GetTokenAsync(ImageName name, string challenge, CancellationToken ct)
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
        Uri uri = new UriBuilder(realmUri) { Query = query.ToString() }.Uri;

        using HttpResponseMessage response = await http.GetAsync(uri, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, name, "auth token", ct).ConfigureAwait(false);
        Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable bodyScope = body.ConfigureAwait(false);
        byte[] bytes = await ReadCappedAsync(body, 1 << 20, "auth token", ct).ConfigureAwait(false);
        try
        {
            using JsonDocument json = JsonDocument.Parse(bytes);
            foreach (string field in new[] { "token", "access_token" })
                if (
                    json.RootElement.TryGetProperty(field, out JsonElement t)
                    && t.GetString() is { Length: > 0 } value
                )
                    return value;
        }
        catch (JsonException) { }
        throw new ImagePipelineException(
            $"Registry {name.Registry} returned no usable auth token."
        );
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
                i = end + 1;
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

    static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        ImageName name,
        string what,
        CancellationToken ct
    )
    {
        if (response.IsSuccessStatusCode)
            return;
        string detail = "";
        try
        {
            Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable bodyScope = body.ConfigureAwait(false);
            detail = Encoding.UTF8.GetString(
                await ReadCappedAsync(body, 4096, what, ct, truncate: true).ConfigureAwait(false)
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
}
