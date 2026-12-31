using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MicroVM.Images;

/// <summary>
/// Pulls images from an OCI distribution registry. With <paramref name="preferCached"/>, a tag that was pulled before
/// isn't looked up again. <paramref name="login"/> is used only for images in its own registry, once that asks for it.
/// </summary>
internal sealed class RegistryClient(
    RegistrySession session,
    BlobStore store,
    ImageLimits limits,
    bool preferCached = false,
    RegistryLogin? login = null
)
{
    /// <summary>Tries for a blob whose download breaks off.</summary>
    private const int DownloadAttempts = 3;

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

    private bool IsStored(Digest digest) => store.Has(digest);

    private long MaxTotalBytes => limits.MaxTotalBytes;

    private static bool IsIndex(ManifestDocument d) =>
        MediaTypes.IsIndex(d.MediaType)
        || (d.MediaType is null && d.Manifests is not null && d.Config is null);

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

    /// <summary>Whether the tag led to an image that was completely downloaded.</summary>
    public bool HasCachedTag(ImageName name) =>
        name.Digest is null && TryReadCachedRef(RefFile(name), out _);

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

    private static bool IsUnavailable(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || (int)status >= 500;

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

    private static string Scheme(ImageName name) =>
        IsLoopbackRegistry(name.Registry) ? "http" : "https";

    /// <summary>
    /// Plain HTTP only for a registry on this machine: its host, without the port, is localhost or a loopback address.
    /// A name like <c>localhost-mirror.example.com</c> is a remote host and uses HTTPS.
    /// </summary>
    internal static bool IsLoopbackRegistry(string registry) =>
        Uri.TryCreate("http://" + registry, UriKind.Absolute, out Uri? uri)
        && uri.IsLoopback
        && uri.PathAndQuery == "/"
        && uri.UserInfo.Length == 0;

    /// <summary>Send, and on a 401, authorize the way the registry asks for and retry once.</summary>
    private async Task<HttpResponseMessage> SendAsync(
        ImageName name,
        Func<HttpRequestMessage> make,
        CancellationToken ct
    )
    {
        AuthorizationKey key = new(name.ApiHost, name.Repository, LoginFor(name));
        HttpRequestMessage request = make();
        if (session.Authorizations.TryGetValue(key, out AuthenticationHeaderValue? known))
            request.Headers.Authorization = known;
        HttpResponseMessage response = await SendOnceAsync(name, request, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        AuthenticationHeaderValue[] challenges = [.. response.Headers.WwwAuthenticate];
        response.Dispose();
        AuthenticationHeaderValue authorization = await AuthorizeAsync(name, challenges, ct)
            .ConfigureAwait(false);
        request = make();
        request.Headers.Authorization = authorization;
        response = await SendOnceAsync(name, request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw AccessRefused(name, HttpStatusCode.Unauthorized);
        }
        session.Authorizations[key] = authorization;
        return response;
    }

    private RegistryLogin? LoginFor(ImageName name) => login?.IsFor(name) == true ? login : null;

    /// <summary>
    /// Answers a 401: with a token from the server that a Bearer challenge names, or with the login itself for a Basic
    /// challenge. Bearer comes first, because it also works without a login.
    /// </summary>
    private async Task<AuthenticationHeaderValue> AuthorizeAsync(
        ImageName name,
        AuthenticationHeaderValue[] challenges,
        CancellationToken ct
    )
    {
        if (Find(challenges, "Bearer")?.Parameter is { } bearer)
            return new AuthenticationHeaderValue(
                "Bearer",
                await GetTokenAsync(name, bearer, ct).ConfigureAwait(false)
            );
        if (Find(challenges, "Basic") is null)
            throw new ImagePipelineException(
                $"Registry {name.Registry} requires a login for {name}, but offers neither Basic nor Bearer authentication."
            );
        return LoginFor(name)?.ToBasicHeader()
            ?? throw AccessRefused(name, HttpStatusCode.Unauthorized);
    }

    private static AuthenticationHeaderValue? Find(
        AuthenticationHeaderValue[] challenges,
        string scheme
    ) =>
        challenges.FirstOrDefault(c => c.Scheme.Equals(scheme, StringComparison.OrdinalIgnoreCase));

    private ImagePipelineException AccessRefused(ImageName name, HttpStatusCode status)
    {
        if (LoginFor(name) is { } user)
            return new(
                $"Registry {name.Registry} refused user '{user.Username}' access to {name} ({(int)status}). The user name or password may be wrong, or the image may not exist or not be open to this user."
            );
        string hint = login is null
            ? "To pull a private image, set LinuxVmOptions.RegistryCredentials, or load it from a `docker save` file."
            : $"The credentials given are for {login.Registry}, so they were not used.";
        return new(
            $"Registry {name.Registry} refused anonymous access to {name} ({(int)status}). The image may be private or not exist. {hint}"
        );
    }

    /// <summary>Returns once the headers are in. Bodies are read through <see cref="OpenBodyAsync"/>, with a size limit.</summary>
    private async Task<HttpResponseMessage> SendOnceAsync(
        ImageName name,
        HttpRequestMessage request,
        CancellationToken ct
    )
    {
        using CancellationTokenSource idle = session.StartIdleTimer();
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            idle.Token
        );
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

    private async Task<Stream> OpenBodyAsync(
        HttpResponseMessage response,
        string what,
        CancellationToken ct,
        Action<int>? onRead = null
    ) =>
        new RegistryBody(
            await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),
            what,
            session,
            onRead
        );

    private async Task<string> GetTokenAsync(ImageName name, string challenge, CancellationToken ct)
    {
        RegistryLogin? user = LoginFor(name);
        Uri uri = TokenUri(name, challenge, withLogin: user is not null);
        HttpRequestMessage request = new(HttpMethod.Get, uri);
        request.Headers.Authorization = user?.ToBasicHeader();
        using HttpResponseMessage response = await SendOnceAsync(name, request, ct)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw AccessRefused(name, response.StatusCode);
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

    /// <summary>
    /// The address a Bearer challenge asks for a token at, with its service and scope. Refuses an address that
    /// would send a login over the network without encryption.
    /// </summary>
    private static Uri TokenUri(ImageName name, string challenge, bool withLogin)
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
        if (withLogin && realmUri.Scheme != Uri.UriSchemeHttps && !realmUri.IsLoopback)
            throw new ImagePipelineException(
                $"Registry {name.Registry} asks for the login to be sent to {realmUri.Host} without encryption. It was not sent."
            );
        List<string> query = [];
        if (realmUri.Query.Length > 1)
            query.Add(realmUri.Query[1..]);
        if (p.TryGetValue("service", out string? service))
            query.Add("service=" + Uri.EscapeDataString(service));
        string scope = p.TryGetValue("scope", out string? s)
            ? s
            : $"repository:{name.Repository}:pull";
        query.Add("scope=" + Uri.EscapeDataString(scope));
        return new UriBuilder(realmUri) { Query = string.Join('&', query) }.Uri;
    }

    /// <summary>The token in a token reply, or null if it has none that can go in a header.</summary>
    private static string? FindToken(byte[] reply)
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

    private async Task EnsureSuccessAsync(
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

    private static async Task<byte[]> ReadCappedAsync(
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
