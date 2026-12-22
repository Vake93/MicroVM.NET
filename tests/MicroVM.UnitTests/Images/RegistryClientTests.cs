namespace MicroVM.UnitTests.Images;

/// <summary>Tag resolution against a fake registry: HEAD first, so unchanged tags cost no pull; 429 falls back to the cache.</summary>
public sealed class RegistryClientTests : IDisposable
{
    readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "microvm-reg-" + Guid.NewGuid().ToString("N")
    );
    readonly FakeRegistry _registry = new();
    readonly ImageName _name = ImageName.Parse("localhost:5000/test:latest");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    RegistryClient Client() =>
        new(new HttpClient(_registry), new BlobStore(_root), new ImageLimits());

    Task<ResolvedImage> PullAsync() =>
        Client().PullAsync(_name, HostPlatform.Current, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("localhost:5000", true)]
    [InlineData("127.0.0.1:5000", true)]
    [InlineData("127.0.0.2", true)]
    [InlineData("[::1]:5000", true)]
    [InlineData("localhost-mirror.example.com", false)]
    [InlineData("localhost.example.com:5000", false)]
    [InlineData("127.0.0.1.example.com", false)]
    [InlineData("docker.io", false)]
    [InlineData("192.168.1.10:5000", false)]
    public void PlainHttpOnlyForALoopbackRegistry(string registry, bool loopback) =>
        Assert.Equal(loopback, RegistryClient.IsLoopbackRegistry(registry));

    [Fact]
    public async Task AnUnchangedTagCostsOnlyAHead()
    {
        ResolvedImage first = await PullAsync();
        Assert.Equal(1, _registry.Count("GET", "/manifests/latest"));

        ResolvedImage second = await PullAsync();
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, _registry.Count("GET", "/manifests/latest")); // no second manifest GET
        Assert.Equal(2, _registry.Count("HEAD", "/manifests/latest"));
        Assert.Equal(2, _registry.Count("GET", "/blobs/")); // config and layer, fetched once
    }

    [Fact]
    public async Task AMovedTagIsFetchedAgain()
    {
        ResolvedImage first = await PullAsync();
        _registry.Publish(layerContent: "v2");
        ResolvedImage second = await PullAsync();
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, _registry.Count("GET", "/manifests/latest"));
    }

    [Fact]
    public async Task RateLimitingFallsBackToTheCachedTag()
    {
        ResolvedImage first = await PullAsync();
        _registry.RateLimited = true;
        ResolvedImage second = await PullAsync();
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task RateLimitingWithoutACachedTagFailsClearly()
    {
        _registry.RateLimited = true;
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(PullAsync);
        Assert.Contains("429", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARegistryWithoutDigestHeadersStillWorks()
    {
        _registry.SendDigestHeader = false;
        ResolvedImage first = await PullAsync();
        ResolvedImage second = await PullAsync();
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, _registry.Count("GET", "/manifests/latest"));
    }

    /// <summary>Serves one single-platform image for localhost:5000/test:latest.</summary>
    sealed class FakeRegistry : HttpMessageHandler
    {
        readonly Dictionary<string, byte[]> _blobs = [];
        readonly List<(string Method, string Path)> _requests = [];
        byte[] _manifest = [];
        string _manifestDigest = "";

        public bool RateLimited { get; set; }
        public bool SendDigestHeader { get; set; } = true;

        public FakeRegistry() => Publish("v1");

        public void Publish(string layerContent)
        {
            byte[] layer = new TarFixture().File("hello.txt", layerContent).Bytes();
            string layerDigest = Digest.Of(layer).ToString();
            byte[] config = Encoding.UTF8.GetBytes(
                "{\"architecture\":\"amd64\",\"os\":\"linux\",\"config\":{\"Cmd\":[\"sh\"]},\"rootfs\":{\"type\":\"layers\",\"diff_ids\":[\""
                    + layerDigest
                    + "\"]}}"
            );
            string configDigest = Digest.Of(config).ToString();
            _blobs[layerDigest] = layer;
            _blobs[configDigest] = config;
            _manifest = Encoding.UTF8.GetBytes(
                $$"""
                {"schemaVersion":2,"mediaType":"application/vnd.oci.image.manifest.v1+json",
                 "config":{"mediaType":"application/vnd.oci.image.config.v1+json","digest":"{{configDigest}}","size":{{config.Length}}},
                 "layers":[{"mediaType":"application/vnd.oci.image.layer.v1.tar","digest":"{{layerDigest}}","size":{{layer.Length}}}]}
                """
            );
            _manifestDigest = Digest.Of(_manifest).ToString();
        }

        public int Count(string method, string pathContains) =>
            _requests.Count(r =>
                r.Method == method && r.Path.Contains(pathContains, StringComparison.Ordinal)
            );

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            lock (_requests)
                _requests.Add((request.Method.Method, path));
            if (RateLimited)
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent(
                            "{\"errors\":[{\"code\":\"TOOMANYREQUESTS\"}]}"
                        ),
                    }
                );

            if (
                path == "/v2/test/manifests/latest"
                || path == $"/v2/test/manifests/{_manifestDigest}"
            )
            {
                HttpResponseMessage response = new(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(
                        request.Method == HttpMethod.Head ? [] : _manifest
                    ),
                };
                response.Content.Headers.ContentType = new(
                    "application/vnd.oci.image.manifest.v1+json"
                );
                if (SendDigestHeader)
                    response.Headers.Add("Docker-Content-Digest", _manifestDigest);
                return Task.FromResult(response);
            }
            const string blobs = "/v2/test/blobs/";
            if (
                path.StartsWith(blobs, StringComparison.Ordinal)
                && _blobs.TryGetValue(path[blobs.Length..], out byte[]? blob)
            )
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(blob),
                    }
                );
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
