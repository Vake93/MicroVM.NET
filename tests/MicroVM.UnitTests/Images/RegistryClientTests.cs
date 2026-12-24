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

    RegistrySession Session() =>
        new(new HttpClient(_registry)) { IdleTimeout = TimeSpan.FromMilliseconds(300) };

    /// <summary>Pulls everything a first start would: manifest, config and layers.</summary>
    async Task<ResolvedImage> PullAsync(bool preferCached)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RegistryClient client = new(
            Session(),
            new BlobStore(_root),
            new ImageLimits(),
            preferCached
        );
        ResolvedImage image = await client.PullAsync(_name, OciPlatform.Current, ct);
        for (int i = 0; i < image.DiffIds.Count; i++)
            await image.Layers.FetchAsync(i, ct);
        await image.RecordTagAsync(ct);
        return image;
    }

    Task<ResolvedImage> PullAsync() => PullAsync(preferCached: false);

    /// <summary>A whole start's work on the image: pull and convert.</summary>
    async Task<Digest> PrepareAsync()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        string agent = Path.Combine(_root, "init");
        await File.WriteAllBytesAsync(agent, [1, 2, 3], ct);
        ImagePipeline pipeline = new(new BlobStore(_root), new ImageLimits(), Session());
        PreparedImage prepared = await pipeline.PrepareAsync(
            _name.ToString(),
            isArchive: false,
            agent,
            RootfsFormat.Erofs,
            ct
        );
        return prepared.Image.Id;
    }

    [Fact]
    public async Task AMovedTagKeepsTheOldImageUntilTheNewOneIsComplete()
    {
        Digest old = await PrepareAsync();
        _registry.Publish(layerContent: "v2");
        _registry.BreaksLayers = true;
        Assert.Equal(old, await PrepareAsync()); // the new layer can't be downloaded
        _registry.RateLimited = true;
        Assert.Equal(old, await PrepareAsync()); // nor can the registry be asked

        _registry.RateLimited = false;
        _registry.BreaksLayers = false;
        Digest moved = await PrepareAsync();
        Assert.NotEqual(old, moved);
        _registry.RateLimited = true;
        Assert.Equal(moved, await PrepareAsync());
    }

    [Fact]
    public async Task AnIncompleteFirstDownloadIsNotRemembered()
    {
        _registry.BreaksLayers = true;
        await Assert.ThrowsAsync<RegistryUnavailableException>(PrepareAsync);
        _registry.RateLimited = true;
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(
            PrepareAsync
        );
        Assert.Contains("429", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IfMissingAsksTheRegistryOnlyOnce()
    {
        ResolvedImage first = await PullAsync(preferCached: true);
        int requests = _registry.Count("", "");
        _registry.Publish(layerContent: "v2");
        ResolvedImage second = await PullAsync(preferCached: true);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(requests, _registry.Count("", ""));
    }

    [Fact]
    public async Task ARegistryThatNeverAnswersFallsBackToTheCachedTag()
    {
        ResolvedImage first = await PullAsync();
        _registry.Hangs = true;
        ResolvedImage second = await PullAsync();
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task ARegistryThatNeverAnswersFailsClearlyWithoutACachedTag()
    {
        _registry.Hangs = true;
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(PullAsync);
        Assert.Contains("did not answer", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABrokenDownloadIsTriedAgain()
    {
        _registry.BreakDownloads = 1;
        await PullAsync();
        Assert.Equal(3, _registry.Count("GET", "/blobs/")); // the config twice, the layer once
    }

    [Fact]
    public async Task DownloadedBytesAreCountedByRegistry()
    {
        using MetricsRecorder metrics = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A port of its own: other tests download from localhost:5000 meanwhile.
        ResolvedImage image = await new RegistryClient(
            Session(),
            new BlobStore(_root),
            new ImageLimits()
        ).PullAsync(ImageName.Parse("localhost:5999/test:latest"), OciPlatform.Current, ct);
        await image.Layers.FetchAsync(0, ct);

        Assert.Equal(
            _registry.BlobBytes,
            metrics
                .Of("microvm.image.download.size")
                .Where(m =>
                    m.Tags["server.address"] is "localhost" && m.Tags["server.port"] is 5999
                )
                .Sum(m => m.Value)
        );
    }

    [Fact]
    public async Task ADownloadThatKeepsBreakingNamesTheBlob()
    {
        _registry.BreakDownloads = int.MaxValue;
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(PullAsync);
        Assert.Contains("broke off", e.Message, StringComparison.Ordinal);
        Assert.Contains("sha256:", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TokensAreReusedAcrossClients()
    {
        _registry.Token = "secret";
        RegistrySession session = Session();
        for (int i = 0; i < 2; i++)
            await new RegistryClient(session, new BlobStore(_root), new ImageLimits()).PullAsync(
                _name,
                OciPlatform.Current,
                TestContext.Current.CancellationToken
            );
        Assert.Equal(1, _registry.Count("GET", "/token"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("{\"token\":5}")]
    [InlineData("{}")]
    public async Task AMalformedTokenReplyIsRejectedClearly(string reply)
    {
        _registry.Token = "secret";
        _registry.TokenReply = reply;
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(PullAsync);
        Assert.Contains("no usable auth token", e.Message, StringComparison.Ordinal);
    }

    /// <summary>The registry picks the token server, which may be a host only this machine can reach.</summary>
    [Fact]
    public async Task AFailingTokenServerOnAnotherHostIsNotQuoted()
    {
        _registry.Token = "secret";
        _registry.Realm = "http://internal.example/token";
        _registry.TokenStatus = HttpStatusCode.Forbidden;
        _registry.TokenReply = "internal details";
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(PullAsync);
        Assert.Contains("403", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("internal details", e.Message, StringComparison.Ordinal);
    }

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
        public bool Hangs { get; set; }

        /// <summary>How many of the next blob downloads break off halfway.</summary>
        public int BreakDownloads { get; set; }

        /// <summary>Whether every layer download breaks off halfway; configs still arrive.</summary>
        public bool BreaksLayers { get; set; }

        /// <summary>When set, requests need this token.</summary>
        public string? Token { get; set; }
        public string Realm { get; set; } = "http://localhost:5000/token";
        public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;
        public string? TokenReply { get; set; }

        public FakeRegistry() => Publish("v1");

        public void Publish(string layerContent)
        {
            byte[] layer = new TarFixture().File("hello.txt", layerContent).Bytes();
            string layerDigest = Digest.Of(layer).ToString();
            byte[] config = Encoding.UTF8.GetBytes(
                $$$"""
                {"architecture":"{{{OciPlatform.Current.Architecture}}}","os":"linux","config":{"Cmd":["sh"]},
                 "rootfs":{"type":"layers","diff_ids":["{{{layerDigest}}}"]}}
                """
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

        public long BlobBytes => _blobs.Values.Sum(b => (long)b.Length);

        public int Count(string method, string pathContains) =>
            _requests.Count(r =>
                (method.Length == 0 || r.Method == method)
                && r.Path.Contains(pathContains, StringComparison.Ordinal)
            );

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (Hangs)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return await AnswerAsync(request);
        }

        Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            lock (_requests)
                _requests.Add((request.Method.Method, path));
            if (path == "/token")
                return Task.FromResult(
                    new HttpResponseMessage(TokenStatus)
                    {
                        Content = new StringContent(TokenReply ?? $"{{\"token\":\"{Token}\"}}"),
                    }
                );
            if (Token is not null && request.Headers.Authorization?.Parameter != Token)
            {
                HttpResponseMessage challenge = new(HttpStatusCode.Unauthorized);
                challenge.Headers.WwwAuthenticate.ParseAdd($"Bearer realm=\"{Realm}\"");
                return Task.FromResult(challenge);
            }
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
            {
                bool isLayer = blob[0] != (byte)'{';
                bool breaks = BreakDownloads > 0 || (BreaksLayers && isLayer);
                if (BreakDownloads > 0)
                    BreakDownloads--;
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = breaks
                            ? new StreamContent(new BreakingStream(blob))
                            : new ByteArrayContent(blob),
                    }
                );
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        /// <summary>Gives half the bytes, then fails as a dropped connection does.</summary>
        sealed class BreakingStream(byte[] data) : MemoryStream(data[..(data.Length / 2)])
        {
            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default
            )
            {
                int n = await base.ReadAsync(buffer, cancellationToken);
                return n > 0
                    ? n
                    : throw new HttpIOException(HttpRequestError.ResponseEnded, "cut off");
            }
        }
    }
}
