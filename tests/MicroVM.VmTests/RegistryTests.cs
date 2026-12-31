using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MicroVM.Images;
using MicroVM.Tests;

namespace MicroVM.VmTests;

/// <summary>
/// Private images from a real registry: the <c>registry</c> image (CNCF Distribution, the reference implementation of
/// the OCI distribution specification) in one VM, and another VM that boots an image pulled from it.
/// </summary>
[Trait("Category", "Vm")]
public class RegistryTests
{
    private const string RegistryImage = "registry:3";
    private const string Repository = "private/app";
    private const string Username = "tester";
    private const string Password = "p@ss:word";

    /// <summary>From <c>htpasswd -Bbn</c> with the user name and password above.</summary>
    private const string PasswordFile =
        "tester:$2y$05$AbOloaQ3paB34Eq.CY79EuGYfScaucjgUk/NbIzPPuZcj3TMJkQWi\n";

    private static AuthenticationHeaderValue BasicLogin =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}")));

    /// <summary>The registry checks the user name and password itself.</summary>
    [Fact]
    public async Task ARegistryWithBasicAuthenticationServesOnlyItsLogin()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        await using LinuxVm registry = await StartRegistryAsync(
            new()
            {
                ["REGISTRY_AUTH"] = "htpasswd",
                ["REGISTRY_AUTH_HTPASSWD_REALM"] = "test",
                ["REGISTRY_AUTH_HTPASSWD_PATH"] = "/auth",
            },
            PasswordFile,
            ct
        );
        await AssertServesOnlyItsLoginAsync(registry, pushAs: BasicLogin, ct);
    }

    /// <summary>The registry accepts tokens signed by a token server, as Docker Hub and GHCR do.</summary>
    [Fact]
    public async Task ARegistryWithATokenServerServesOnlyItsLogin()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        using TokenServer tokens = new(BasicLogin.ToString(), ct);
        await using LinuxVm registry = await StartRegistryAsync(
            new()
            {
                ["REGISTRY_AUTH"] = "token",
                ["REGISTRY_AUTH_TOKEN_REALM"] = tokens.Realm,
                ["REGISTRY_AUTH_TOKEN_SERVICE"] = TokenServer.Service,
                ["REGISTRY_AUTH_TOKEN_ISSUER"] = TokenServer.Issuer,
                ["REGISTRY_AUTH_TOKEN_ROOTCERTBUNDLE"] = "/auth",
            },
            tokens.CertificatePem,
            ct
        );
        AuthenticationHeaderValue push = new("Bearer", tokens.Issue(Repository, "pull", "push"));
        await AssertServesOnlyItsLoginAsync(registry, push, ct);
    }

    /// <param name="settings">Registry settings, as environment variables.</param>
    /// <param name="authFile">The content of /auth in the guest, which the settings refer to.</param>
    private static async Task<LinuxVm> StartRegistryAsync(
        Dictionary<string, string> settings,
        string authFile,
        CancellationToken ct
    )
    {
        const string script =
            "printf %s \"$AUTH_FILE\" > /auth && exec /entrypoint.sh /etc/distribution/config.yml";
        LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = RegistryImage,
                Entrypoint = ["sh", "-c", script],
                Environment = new Dictionary<string, string>(settings) { ["AUTH_FILE"] = authFile },
                Network = new()
                {
                    Access = NetworkAccess.None,
                    Ports = { new PortForward(HostPort: 0, GuestPort: 5000) },
                },
            },
            ct
        );
        try
        {
            await WaitUntilReadyAsync(vm, ct);
            return vm;
        }
        catch
        {
            await vm.DisposeAsync();
            throw;
        }
    }

    /// <summary>Ready means that it answers, and refuses a request without a login.</summary>
    private static async Task WaitUntilReadyAsync(LinuxVm registry, CancellationToken ct)
    {
        IVmProcess process = Require.NotNull(registry.MainProcess);
        Task<int> exited = process.WaitForExitAsync(ct);
        Task listens = registry.WaitForListenerAsync(5000, ct);
        if (await Task.WhenAny(exited, listens) == exited)
        {
            using StreamReader errors = new(process.StandardError);
            Assert.Fail(
                $"The registry exited with {await exited}: {await errors.ReadToEndAsync(ct)}"
            );
        }
        await listens;
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
        using HttpResponseMessage response = await http.GetAsync(
            $"http://{HostOf(registry)}/v2/",
            ct
        );
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static string HostOf(LinuxVm registry) => $"127.0.0.1:{registry.Ports[0].HostPort}";

    private static async Task AssertServesOnlyItsLoginAsync(
        LinuxVm registry,
        AuthenticationHeaderValue pushAs,
        CancellationToken ct
    )
    {
        string host = HostOf(registry);
        string image = $"{host}/{Repository}:1";
        string marker = Guid.NewGuid().ToString();
        RegistryCredentials login = new(host, Username, Password);
        List<string> pushed = await PushAsync(host, pushAs, marker, ct);
        try
        {
            // Refusals come first, while nothing is cached.
            await AssertRefusedAsync(image, null, "RegistryCredentials", ct);
            await AssertRefusedAsync(image, login with { Password = "hunter2" }, Username, ct);
            await AssertRefusedAsync(image, login with { Registry = "ghcr.io" }, "ghcr.io", ct);

            List<VmStartProgress> reports = [];
            await using (
                LinuxVm vm = await LinuxVm.StartAsync(Options(image, login), reports.Add, ct)
            )
            {
                ExecResult r = await vm.ExecAsync(["cat", "/marker"], ct);
                Assert.Equal(marker, r.StandardOutput);
            }

            Assert.Equal(
                [
                    VmStartStage.ResolvingImage,
                    VmStartStage.DownloadingImage,
                    VmStartStage.PreparingDisk,
                    VmStartStage.Booting,
                    VmStartStage.Running,
                ],
                reports.Select(p => p.Stage).Distinct()
            );
            VmStartProgress downloaded = reports.Last(p =>
                p.Stage == VmStartStage.DownloadingImage
            );
            Assert.Equal(100, downloaded.Percent);
            Assert.True(downloaded.DownloadBytes > 0);
            Assert.Equal(downloaded.DownloadBytes, downloaded.DownloadedBytes);

            // Neither the token that worked nor the cached image lets another caller in.
            await AssertRefusedAsync(image, null, "RegistryCredentials", ct);

            // The default policy doesn't ask the registry for a cached image, so it needs no login.
            LinuxVmOptions cached = Options(image, login: null) with
            {
                Pull = PullPolicy.IfMissing,
            };
            await using (LinuxVm vm = await LinuxVm.StartAsync(cached, ct))
            {
                ExecResult r = await vm.ExecAsync(["cat", "/marker"], ct);
                Assert.Equal(marker, r.StandardOutput);
            }
        }
        finally
        {
            string tagFile = Digest.Of(Encoding.UTF8.GetBytes(image)).Hex;
            TestImages.Forget([.. pushed, tagFile]);
        }
    }

    private static LinuxVmOptions Options(string image, RegistryCredentials? login) =>
        new()
        {
            Image = image,
            RegistryCredentials = login,
            Pull = PullPolicy.Always,
            StartMainProcess = false,
            Network = null,
        };

    private static async Task AssertRefusedAsync(
        string image,
        RegistryCredentials? login,
        string expected,
        CancellationToken ct
    )
    {
        ImageException e = await Assert.ThrowsAsync<ImageException>(() =>
            LinuxVm.StartAsync(Options(image, login), ct)
        );
        Assert.Contains("401", e.Message, StringComparison.Ordinal);
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(login?.Password ?? Password, e.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Pushes alpine with a /marker file, under tag 1, as an image index with one platform. Returns the hex digests of
    /// everything pushed.
    /// </summary>
    private static async Task<List<string>> PushAsync(
        string host,
        AuthenticationHeaderValue authorization,
        string marker,
        CancellationToken ct
    )
    {
        const string ManifestType = "application/vnd.oci.image.manifest.v1+json";
        const string IndexType = "application/vnd.oci.image.index.v1+json";
        using HttpClient http = new() { BaseAddress = new Uri($"http://{host}") };
        http.DefaultRequestHeaders.Authorization = authorization;
        List<string> pushed = [];

        async Task<object> PushBlobAsync(string mediaType, byte[] data)
        {
            Digest digest = Digest.Of(data);
            pushed.Add(digest.Hex);
            using HttpResponseMessage begun = await http.PostAsync(
                $"/v2/{Repository}/blobs/uploads/",
                null,
                ct
            );
            await AssertCreatedAsync(begun, HttpStatusCode.Accepted, ct);
            Uri upload = new(http.BaseAddress, Require.NotNull(begun.Headers.Location));
            using HttpResponseMessage done = await http.PutAsync(
                $"{upload}{(upload.Query.Length > 0 ? '&' : '?')}digest={digest}",
                new ByteArrayContent(data),
                ct
            );
            await AssertCreatedAsync(done, HttpStatusCode.Created, ct);
            return new
            {
                mediaType,
                digest = digest.ToString(),
                size = data.Length,
            };
        }

        async Task<(Digest Digest, long Size)> PushManifestAsync(
            string? tag,
            string mediaType,
            object manifest
        )
        {
            byte[] data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest);
            Digest digest = Digest.Of(data);
            pushed.Add(digest.Hex);
            ByteArrayContent content = new(data);
            content.Headers.ContentType = new(mediaType);
            using HttpResponseMessage done = await http.PutAsync(
                $"/v2/{Repository}/manifests/{tag ?? digest.ToString()}",
                content,
                ct
            );
            await AssertCreatedAsync(done, HttpStatusCode.Created, ct);
            return (digest, data.Length);
        }

        // Alpine's layers uncompressed, and ours with gzip: registries serve both.
        (LayerTars alpine, IReadOnlyList<string> env) = await TestImages.AlpineAsync(ct);
        using LayerTars alpineScope = alpine;
        List<string> diffIds = [];
        List<object> layers = [];
        foreach (string path in alpine)
        {
            byte[] tar = await File.ReadAllBytesAsync(path, ct);
            diffIds.Add(Digest.Of(tar).ToString());
            layers.Add(await PushBlobAsync("application/vnd.oci.image.layer.v1.tar", tar));
        }
        byte[] markerTar = MarkerLayer(marker);
        diffIds.Add(Digest.Of(markerTar).ToString());
        layers.Add(
            await PushBlobAsync("application/vnd.oci.image.layer.v1.tar+gzip", Gzip(markerTar))
        );

        object platform = new { architecture = OciPlatform.Current.Architecture, os = "linux" };
        object config = await PushBlobAsync(
            "application/vnd.oci.image.config.v1+json",
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    architecture = OciPlatform.Current.Architecture,
                    os = "linux",
                    config = new { Env = env },
                    rootfs = new { type = "layers", diff_ids = diffIds },
                }
            )
        );
        (Digest manifest, long size) = await PushManifestAsync(
            tag: null,
            ManifestType,
            new
            {
                schemaVersion = 2,
                mediaType = ManifestType,
                config,
                layers,
            }
        );
        await PushManifestAsync(
            tag: "1",
            IndexType,
            new
            {
                schemaVersion = 2,
                mediaType = IndexType,
                manifests = new[]
                {
                    new
                    {
                        mediaType = ManifestType,
                        digest = manifest.ToString(),
                        size,
                        platform,
                    },
                },
            }
        );
        return pushed;
    }

    private static async Task AssertCreatedAsync(
        HttpResponseMessage response,
        HttpStatusCode expected,
        CancellationToken ct
    ) =>
        Assert.True(
            response.StatusCode == expected,
            $"Push: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}"
        );

    private static byte[] MarkerLayer(string marker)
    {
        using MemoryStream tar = new();
        RawTar.WriteFile(tar, "marker", Encoding.UTF8.GetBytes(marker), 0x1A4, []);
        RawTar.WriteEnd(tar);
        return tar.ToArray();
    }

    private static byte[] Gzip(byte[] data)
    {
        using MemoryStream compressed = new();
        using (GZipStream gzip = new(compressed, CompressionLevel.Fastest))
            gzip.Write(data);
        return compressed.ToArray();
    }
}
