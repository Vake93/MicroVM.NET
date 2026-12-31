using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace MicroVM.Images;

// Talking HTTP to a registry: authorization, time limits, size limits and error replies.
internal sealed partial class RegistryClient
{
    /// <summary>
    /// Plain HTTP only for a registry on this machine: its host, without the port, is localhost or a loopback address.
    /// A name like <c>localhost-mirror.example.com</c> is a remote host and uses HTTPS.
    /// </summary>
    internal static bool IsLoopbackRegistry(string registry) =>
        Uri.TryCreate("http://" + registry, UriKind.Absolute, out Uri? uri)
        && uri.IsLoopback
        && uri.PathAndQuery == "/"
        && uri.UserInfo.Length == 0;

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

    private static bool IsUnavailable(HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests || (int)status >= 500;

    private static string Scheme(ImageName name) =>
        IsLoopbackRegistry(name.Registry) ? "http" : "https";

    private static AuthenticationHeaderValue? Find(
        AuthenticationHeaderValue[] challenges,
        string scheme
    ) =>
        challenges.FirstOrDefault(c => c.Scheme.Equals(scheme, StringComparison.OrdinalIgnoreCase));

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
}
