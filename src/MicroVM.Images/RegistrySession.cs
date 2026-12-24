using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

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
