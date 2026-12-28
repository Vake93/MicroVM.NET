using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace MicroVM.VmTests;

/// <summary>
/// A registry's token server on the host's 127.0.0.1. Like Docker Hub's, it gives everyone a token, but one that opens
/// the repository only for the right login. A wrong login gets a 401.
/// </summary>
internal sealed class TokenServer : IDisposable
{
    public const string Issuer = "test-issuer";
    public const string Service = "test-registry";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly RSA _key = RSA.Create(2048);
    private readonly X509Certificate2 _certificate;
    private readonly string _login;

    /// <param name="login">The Authorization header that gets access.</param>
    public TokenServer(string login, CancellationToken ct)
    {
        _login = login;
        CertificateRequest request = new(
            "CN=" + Issuer,
            _key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );
        DateTimeOffset now = DateTimeOffset.UtcNow;
        _certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        _listener.Start();
        _ = Task.Run(() => ServeAsync(ct), ct);
    }

    public string Realm => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/token";

    /// <summary>What the registry needs to check the tokens.</summary>
    public string CertificatePem => _certificate.ExportCertificatePem();

    public void Dispose()
    {
        _listener.Stop();
        _certificate.Dispose();
        _key.Dispose();
    }

    /// <summary>A token for these actions on a repository (none: a valid token that opens nothing).</summary>
    public string Issue(string repository, params string[] actions)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = Encode(
            new
            {
                typ = "JWT",
                alg = "RS256",
                x5c = new[] { Convert.ToBase64String(_certificate.RawData) },
            }
        );
        string claims = Encode(
            new
            {
                iss = Issuer,
                sub = "",
                aud = Service,
                iat = now,
                nbf = now - 60, // the guest's clock can be a little behind
                exp = now + 300,
                jti = Guid.NewGuid().ToString(),
                access = new[]
                {
                    new
                    {
                        type = "repository",
                        name = repository,
                        actions,
                    },
                },
            }
        );
        byte[] signature = _key.SignData(
            Encoding.ASCII.GetBytes($"{header}.{claims}"),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );
        return $"{header}.{claims}.{Base64Url.EncodeToString(signature)}";
    }

    private static string Encode(object part) =>
        Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(part));

    private async Task ServeAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(ct);
                await AnswerAsync(client.GetStream(), ct);
            }
        }
        catch (Exception e)
            when (e
                    is SocketException
                        or IOException
                        or OperationCanceledException
                        or ObjectDisposedException
            ) { }
    }

    private async Task AnswerAsync(NetworkStream stream, CancellationToken ct)
    {
        using StreamReader reader = new(stream, leaveOpen: true);
        string request = await reader.ReadLineAsync(ct) ?? "";
        string? login = null;
        while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
            if (line.StartsWith("Authorization: ", StringComparison.OrdinalIgnoreCase))
                login = line["Authorization: ".Length..];

        bool refused = login is not null && login != _login;
        string body = refused
            ? "{}"
            : JsonSerializer.Serialize(
                new { token = Issue(RepositoryIn(request), login is null ? [] : ["pull"]) }
            );
        string reply =
            $"HTTP/1.1 {(refused ? "401 Unauthorized" : "200 OK")}\r\nContent-Type: application/json\r\n"
            + $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), ct);
    }

    /// <summary>The repository in "GET /token?service=...&amp;scope=repository:NAME:pull HTTP/1.1".</summary>
    private static string RepositoryIn(string request)
    {
        string scope = Uri.UnescapeDataString(request.Split(' ')[1]).Split("scope=")[1];
        return scope.Split(':')[1];
    }
}
