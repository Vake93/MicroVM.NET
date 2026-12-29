using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace MicroVM.Images;

/// <summary>
/// Connections to registries, and what they accept. One lasts as long as the process, so a start by tag costs one
/// request instead of new connections and a new token.
/// </summary>
internal sealed class RegistrySession(HttpClient http)
{
    public static readonly RegistrySession Shared = new(CreateHttpClient());

    public HttpClient Http { get; } = http;

    /// <summary>Authorizations that worked. An expired token gets a 401, and is then replaced.</summary>
    public ConcurrentDictionary<
        AuthorizationKey,
        AuthenticationHeaderValue
    > Authorizations { get; } = new();

    /// <summary>How long a registry may send nothing, during a request or a download.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>For <see cref="IdleTimeout"/> and the waits before a download is tried again.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Is cancelled after <see cref="IdleTimeout"/>, unless disposed before.</summary>
    public CancellationTokenSource StartIdleTimer() => new(IdleTimeout, Clock);

    private static HttpClient CreateHttpClient() =>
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
                UserAgent = { new ProductInfoHeaderValue("microvm", LibraryMeter.Version) },
            },
        };
}

/// <summary>What an authorization is for. The login is part of it, so that one caller's access never serves another.</summary>
internal readonly record struct AuthorizationKey(
    string ApiHost,
    string Repository,
    RegistryLogin? Login
);
