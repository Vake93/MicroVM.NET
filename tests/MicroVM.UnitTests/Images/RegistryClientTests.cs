namespace MicroVM.UnitTests.Images;

/// <summary>Tag resolution against a fake registry: HEAD first, so unchanged tags cost no pull; 429 falls back to the cache.</summary>
public sealed class RegistryClientTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "microvm-reg-" + Guid.NewGuid().ToString("N")
    );
    private readonly TestClock _clock = new();
    private readonly FakeRegistry _registry;
    private readonly ImageName _name = ImageName.Parse("localhost:5000/test:latest");

    public RegistryClientTests() => _registry = new FakeRegistry(_clock);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private RegistrySession Session() =>
        new(new HttpClient(_registry) { Timeout = Timeout.InfiniteTimeSpan }) { Clock = _clock };

    private BlobStore Store() => new(_root, HostPlatforms.Current.CreateUserDirectory);

    /// <summary>With a session of its own, unless given.</summary>
    private RegistryClient Client(
        RegistrySession? session = null,
        bool preferCached = false,
        RegistryLogin? login = null
    ) => new(session ?? Session(), Store(), new ImageLimits(), preferCached, login);

    /// <summary>Lets the waits before the second and the last try of a download pass.</summary>
    private async Task<T> AfterAllTriesAsync<T>(Task<T> work)
    {
        await _clock.PassAsync(TimeSpan.FromSeconds(1));
        await _clock.PassAsync(TimeSpan.FromSeconds(2));
        return await work;
    }

    /// <summary>Pulls everything a first start would: manifest, config and layers.</summary>
    private async Task<ResolvedImage> PullAsync(bool preferCached)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ResolvedImage image = await Client(preferCached: preferCached)
            .PullAsync(_name, OciPlatform.Current, ct);
        for (int i = 0; i < image.DiffIds.Count; i++)
            await image.Layers.FetchAsync(i, progress: null, ct);
        await image.RecordTagAsync(ct);
        return image;
    }

    private Task<ResolvedImage> PullAsync() => PullAsync(preferCached: false);

    /// <summary>A whole start's work on the image: pull and convert.</summary>
    private async Task<Digest> PrepareAsync(Action<ImageProgress>? onProgress = null)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_root);
        string agent = Path.Combine(_root, "init");
        await File.WriteAllBytesAsync(agent, [1, 2, 3], ct);
        ImagePipeline pipeline = new(Store(), new ImageLimits(), Session(), onProgress: onProgress);
        PreparedImage prepared = await pipeline.PrepareAsync(
            _name.ToString(),
            isArchive: false,
            agent,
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
        Assert.Equal(old, await AfterAllTriesAsync(PrepareAsync())); // the new layer can't be downloaded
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
        await Assert.ThrowsAsync<RegistryUnavailableException>(() =>
            AfterAllTriesAsync(PrepareAsync())
        );
        _registry.RateLimited = true;
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(() =>
            PrepareAsync()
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
        ResolvedImage second = await PullAsync()
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task ARegistryThatNeverAnswersFailsClearlyWithoutACachedTag()
    {
        _registry.Hangs = true;
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(() =>
            PullAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)
        );
        Assert.Contains("did not answer", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABrokenDownloadIsTriedAgain()
    {
        _registry.BreakDownloads = 1;
        Task pull = PullAsync();
        await _clock.PassAsync(TimeSpan.FromSeconds(1));
        await pull;
        Assert.Equal(3, _registry.Count("GET", "/blobs/")); // the config twice, the layer once
    }

    /// <summary>The layer breaks off halfway once, then arrives.</summary>
    [Fact]
    public async Task ADownloadReportsItsProgressAndThenTheConversion()
    {
        List<ImageProgress> reports = [];
        await PrepareAsync(); // so that the next one needs only a new layer
        _registry.Publish(layerContent: new string('x', 50_000));
        _registry.BreaksNextLayer = true;
        Task prepare = PrepareAsync(reports.Add);
        await _clock.PassAsync(TimeSpan.FromSeconds(1));
        await prepare;

        ImageProgress[] downloads = [.. reports.TakeWhile(r => r.IsDownload)];
        Assert.Equal([0, 50, 100], downloads.Select(r => r.Percent));
        Assert.All(downloads, r =>
            Assert.Equal(r.Percent, 100 * r.DownloadedBytes / r.DownloadBytes)
        );
        ImageProgress[] conversion = [.. reports.Skip(downloads.Length)];
        Assert.All(conversion, r => Assert.False(r.IsDownload));
        Assert.Equal(100, conversion[^1].Percent);
    }

    [Fact]
    public async Task AStalledDownloadIsTriedAgain()
    {
        _registry.StallsNextDownload = true;
        Task pull = PullAsync();
        await _clock.PassAsync(TimeSpan.FromSeconds(1));
        await pull;
        Assert.Equal(3, _registry.Count("GET", "/blobs/")); // the config twice, the layer once
    }

    [Fact]
    public async Task DownloadedBytesAreCountedByRegistry()
    {
        using MetricsRecorder metrics = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        // A port of its own: other tests download from localhost:5000 meanwhile.
        ResolvedImage image = await Client()
            .PullAsync(ImageName.Parse("localhost:5999/test:latest"), OciPlatform.Current, ct);
        await image.Layers.FetchAsync(0, progress: null, ct);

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
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(() =>
            AfterAllTriesAsync(PullAsync())
        );
        Assert.Contains("broke off", e.Message, StringComparison.Ordinal);
        Assert.Contains("sha256:", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TokensAreReusedAcrossClients()
    {
        _registry.Token = "secret";
        RegistrySession session = Session();
        for (int i = 0; i < 2; i++)
            await Client(session)
                .PullAsync(_name, OciPlatform.Current, TestContext.Current.CancellationToken);
        Assert.Equal(1, _registry.Count("GET", "/token"));
    }

    /// <summary>A session lives as long as the app, but a registry's token only for minutes.</summary>
    [Fact]
    public async Task AnExpiredTokenIsReplaced()
    {
        _registry.Token = "first";
        RegistrySession session = Session();
        await PullAsync(session, login: null);
        _registry.Token = "second"; // from now on, the first one gets a 401
        await PullAsync(session, login: null);
        await PullAsync(session, login: null);
        Assert.Equal(2, _registry.Count("GET", "/token"));
    }

    [Theory]
    [InlineData("[]")]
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
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)] // reported as a refusal
    [InlineData(HttpStatusCode.BadRequest)] // reported as a failed request, which quotes the registry's own replies
    public async Task AFailingTokenServerOnAnotherHostIsNotQuoted(HttpStatusCode status)
    {
        _registry.Token = "secret";
        _registry.Realm = "http://internal.example/token";
        _registry.TokenStatus = status;
        _registry.TokenReply = "internal details";
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(PullAsync);
        Assert.Contains($"{(int)status}", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("internal details", e.Message, StringComparison.Ordinal);
    }

    private const string Password = "pass:wörd";
    private static readonly RegistryLogin User = new("localhost:5000", "user", Password);

    /// <summary>"user:pass:wörd" in UTF-8 and base64.</summary>
    private const string UserHeader = "Basic dXNlcjpwYXNzOnfDtnJk";

    private async Task PullAsync(RegistrySession session, RegistryLogin? login)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ResolvedImage image = await Client(session, login: login)
            .PullAsync(_name, OciPlatform.Current, ct);
        await image.Layers.FetchAsync(0, progress: null, ct);
    }

    private Task PullAsync(RegistryLogin? login) => PullAsync(Session(), login);

    private async Task<string> RefusalAsync(RegistrySession session, RegistryLogin? login)
    {
        ImagePipelineException e = await Assert.ThrowsAnyAsync<ImagePipelineException>(() =>
            PullAsync(session, login)
        );
        Assert.DoesNotContain(login?.Password ?? Password, e.Message, StringComparison.Ordinal);
        return e.Message;
    }

    private Task<string> RefusalAsync(RegistryLogin? login) => RefusalAsync(Session(), login);

    [Fact]
    public async Task ABasicRegistryGetsTheLogin()
    {
        _registry.Login = UserHeader;
        await PullAsync(User);
        // Asked for once, then sent with every request: HEAD, manifest, config and layer.
        Assert.Equal(5, _registry.Count("", "/v2/"));
        Assert.Equal(4, _registry.Authorizations.Count);
    }

    [Fact]
    public async Task ABearerRegistryGetsATokenAndNeverTheLogin()
    {
        _registry.Token = "secret";
        _registry.Login = UserHeader;
        await PullAsync(User);
        Assert.Equal(1, _registry.Count("GET", "/token"));
        Assert.Equal($"/token {UserHeader}", _registry.Authorizations[0]);
        Assert.All(_registry.Authorizations.Skip(1), a =>
            Assert.EndsWith(" Bearer secret", a, StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task BearerIsUsedWhenBothAreOffered()
    {
        _registry.Token = "secret";
        _registry.Challenge = $"Basic realm=\"r\", Bearer realm=\"{_registry.Realm}\"";
        await PullAsync(login: null);
        Assert.Equal(1, _registry.Count("GET", "/token"));
    }

    [Fact]
    public async Task ALoginThatIsNotAskedForIsNotSent()
    {
        await PullAsync(User);
        Assert.Empty(_registry.Authorizations);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public async Task ALoginForAnotherRegistryIsNotSent(string? token)
    {
        _registry.Token = token;
        _registry.Login = UserHeader;
        string message = await RefusalAsync(User with { Registry = "ghcr.io" });
        Assert.Contains("anonymous", message, StringComparison.Ordinal);
        Assert.Contains("for ghcr.io", message, StringComparison.Ordinal);
        Assert.Empty(_registry.Authorizations);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public async Task ARefusedLoginNamesTheUser(string? token)
    {
        _registry.Token = token;
        _registry.Login = UserHeader;
        string message = await RefusalAsync(User with { Password = "hunter2" });
        Assert.Contains("'user'", message, StringComparison.Ordinal);
        Assert.Contains("401", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public async Task APrivateImageWithoutALoginSaysHowToGiveOne(string? token)
    {
        _registry.Token = token;
        _registry.Login = UserHeader;
        string message = await RefusalAsync(login: null);
        Assert.Contains("LinuxVmOptions.RegistryCredentials", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("secret")]
    public async Task OneCallersAccessDoesNotServeAnother(string? token)
    {
        _registry.Token = token;
        _registry.Login = UserHeader;
        RegistrySession session = Session();
        await PullAsync(session, User);
        await RefusalAsync(session, login: null);
        await RefusalAsync(session, User with { Password = "hunter2" });
    }

    [Fact]
    public async Task ALoginIsNotSentUnencryptedToAnotherMachine()
    {
        _registry.Token = "secret";
        _registry.Realm = "http://auth.example/token";
        string message = await RefusalAsync(User);
        Assert.Contains("auth.example without encryption", message, StringComparison.Ordinal);
        Assert.Equal(0, _registry.Count("", "/token"));
    }

    [Fact]
    public async Task ATokenServersOwnQueryIsKept()
    {
        _registry.Token = "secret";
        _registry.Realm = "http://localhost:5000/token?tenant=a";
        await PullAsync();
        Assert.Equal("?tenant=a&scope=repository%3Atest%3Apull", _registry.TokenQuery);
    }

    [Fact]
    public async Task AnUnknownAuthenticationSchemeIsRejectedClearly()
    {
        _registry.Login = UserHeader;
        _registry.Challenge = "Negotiate";
        string message = await RefusalAsync(User);
        Assert.Contains("neither Basic nor Bearer", message, StringComparison.Ordinal);
        Assert.Empty(_registry.Authorizations);
    }

    [Theory]
    [InlineData("docker.io", "alpine", true)]
    [InlineData("index.docker.io", "alpine", true)]
    [InlineData("INDEX.docker.io", "alpine", true)]
    [InlineData("GHCR.io", "ghcr.io/org/app", true)]
    [InlineData("ghcr.io", "alpine", false)]
    [InlineData("docker.io", "ghcr.io/org/app", false)]
    [InlineData("localhost", "localhost:5000/app", false)]
    [InlineData("example.com", "sub.example.com/app", false)]
    public void ALoginIsForItsOwnRegistryOnly(string registry, string image, bool matches) =>
        Assert.Equal(
            matches,
            new RegistryLogin(registry, "user", Password).IsFor(ImageName.Parse(image))
        );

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

    /// <summary>A manifest that gives a wrong size is refused whether or not the layer is in the cache.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALayerOfAnotherSizeThanTheManifestGivesIsRejected(bool cached)
    {
        if (cached)
            await PullAsync();
        _registry.Publish("v1", sizeError: 1);
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            PullAsync()
        );
        Assert.Matches(@"^Blob sha256:\w+ is \d+ bytes, expected \d+\.$", e.Message);

        if (!cached)
            return;
        _registry.Publish("v1");
        int downloads = _registry.Count("GET", "/blobs/");
        await PullAsync(); // the cached layer itself is good
        Assert.Equal(downloads, _registry.Count("GET", "/blobs/"));
    }

    [Fact]
    public async Task RateLimitingFallsBackToTheCachedTag()
    {
        ResolvedImage first = await PullAsync();
        _registry.RateLimited = true;
        ResolvedImage second = await PullAsync();
        Assert.Equal(first.Id, second.Id);
    }

    [Theory]
    [InlineData(null)] // no connection, as on a machine that is offline
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task AnOutageFallsBackToTheCachedTag(HttpStatusCode? status)
    {
        ResolvedImage first = await PullAsync();
        _registry.Outage = () =>
            status is { } code
                ? new HttpResponseMessage(code)
                : throw new HttpRequestException(HttpRequestError.ConnectionError, "offline");
        ResolvedImage second = await PullAsync();
        Assert.Equal(first.Id, second.Id);
    }

    /// <summary>Access that was taken away ends a start with Always, although the image is in the cache.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ARefusalDoesNotFallBackToTheCachedTag(HttpStatusCode status)
    {
        await PrepareAsync();
        if (status == HttpStatusCode.Unauthorized)
            _registry.Login = UserHeader;
        else
            _registry.Outage = () => new HttpResponseMessage(status);
        await Assert.ThrowsAsync<ImagePipelineException>(() => PrepareAsync());
    }

    private Task<ResolvedImage> PullPinnedAsync(string digest) =>
        Client()
            .PullAsync(
                ImageName.Parse($"localhost:5000/test@{digest}"),
                OciPlatform.Current,
                TestContext.Current.CancellationToken
            );

    [Fact]
    public async Task ACachedPinnedImageNeedsNoRegistry()
    {
        string digest = _registry.ManifestDigest;
        ResolvedImage first = await PullPinnedAsync(digest);
        Assert.Equal(digest, first.Id.ToString());
        int requests = _registry.Count("", "");
        ResolvedImage second = await PullPinnedAsync(digest);
        Assert.Equal(digest, second.Id.ToString());
        Assert.Equal(requests, _registry.Count("", ""));
    }

    [Fact]
    public async Task AnotherImageThanThePinnedOneIsRejected()
    {
        _registry.IgnoresReferences = true;
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(() =>
            PullPinnedAsync("sha256:" + new string('0', 64))
        );
        Assert.Contains("mismatch", e.Message, StringComparison.Ordinal);
    }

    /// <summary>As in an archive, which also goes through <see cref="OciPlatform.FollowIndexesAsync"/>.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)] // one entry without a platform: its config has it
    [InlineData(2, false)]
    [InlineData(OciPlatform.MaxIndexes, true)]
    public async Task AnIndexLeadsToTheImage(int indexes, bool withPlatform)
    {
        string image = _registry.ManifestDigest;
        for (int i = 0; i < indexes; i++)
            _registry.PutInIndex(withPlatform ? OciPlatform.Current.Architecture : null);
        Assert.Equal(image, (await PullAsync()).Id.ToString());
    }

    [Fact]
    public async Task AnIndexWithoutAnImageForThisHostIsRejected()
    {
        _registry.PutInIndex("s390x");
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(PullAsync);
        Assert.Contains("Available platforms: linux/s390x.", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IndexesNestedTooDeeplyAreRejected()
    {
        for (int i = 0; i <= OciPlatform.MaxIndexes; i++)
            _registry.PutInIndex();
        ImagePipelineException e = await Assert.ThrowsAsync<ImagePipelineException>(PullAsync);
        Assert.Contains("nested too deeply", e.Message, StringComparison.Ordinal);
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
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private readonly TestClock _clock;
        private readonly Dictionary<string, byte[]> _blobs = [];
        private readonly Dictionary<string, byte[]> _listed = []; // manifests in an index
        private readonly List<(string Method, string Path)> _requests = [];
        private byte[] _manifest = [];
        private string _manifestDigest = "";

        public bool RateLimited { get; set; }
        public bool SendDigestHeader { get; set; } = true;
        public bool Hangs { get; set; }

        /// <summary>When set, how every request ends.</summary>
        public Func<HttpResponseMessage>? Outage { get; set; }

        /// <summary>Whether every manifest request gets the current manifest, whatever it asks for.</summary>
        public bool IgnoresReferences { get; set; }

        /// <summary>How many of the next blob downloads break off halfway.</summary>
        public int BreakDownloads { get; set; }

        /// <summary>Whether the next blob download stops halfway, with its connection open.</summary>
        public bool StallsNextDownload { get; set; }

        /// <summary>Whether every layer download breaks off halfway; configs still arrive.</summary>
        public bool BreaksLayers { get; set; }

        /// <summary>Whether the next layer download breaks off halfway.</summary>
        public bool BreaksNextLayer { get; set; }

        /// <summary>When set, requests need this token.</summary>
        public string? Token { get; set; }
        public string Realm { get; set; } = "http://localhost:5000/token";
        public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;
        public string? TokenReply { get; set; }
        public string? TokenQuery { get; private set; }

        /// <summary>
        /// When set, the Authorization header that a login has to give: to the token server if there is a
        /// <see cref="Token"/>, else to the registry.
        /// </summary>
        public string? Login { get; set; }

        /// <summary>What a refused request is asked for. null = what <see cref="Token"/> and <see cref="Login"/> need.</summary>
        public string? Challenge { get; set; }

        /// <summary>Path and Authorization header of each request that had one.</summary>
        public List<string> Authorizations { get; } = [];

        public FakeRegistry(TestClock clock)
        {
            _clock = clock;
            Publish("v1");
        }

        /// <param name="layerContent">What the layer's one file holds.</param>
        /// <param name="sizeError">By how much the manifest gives a larger layer than there is.</param>
        public void Publish(string layerContent, int sizeError = 0)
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
                 "layers":[{"mediaType":"application/vnd.oci.image.layer.v1.tar","digest":"{{layerDigest}}","size":{{layer.Length
                    + sizeError}}}]}
                """
            );
            _manifestDigest = Digest.Of(_manifest).ToString();
        }

        /// <summary>Makes the tag an index that lists only what it was before.</summary>
        public void PutInIndex(string? architecture = null)
        {
            _listed[_manifestDigest] = _manifest;
            string platform = architecture is null
                ? ""
                : $$""","platform":{"os":"linux","architecture":"{{architecture}}"}""";
            _manifest = Encoding.UTF8.GetBytes(
                $$"""
                {"schemaVersion":2,"mediaType":"application/vnd.oci.image.index.v1+json",
                 "manifests":[{"digest":"{{_manifestDigest}}","size":{{_manifest.Length}}{{platform}}}]}
                """
            );
            _manifestDigest = Digest.Of(_manifest).ToString();
        }

        public string ManifestDigest => _manifestDigest;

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
                await StaySilentAsync(_clock, cancellationToken);
            if (Outage is { } outage)
                return outage();
            return await AnswerAsync(request);
        }

        /// <summary>Until the client gives up, which it does after its idle timeout.</summary>
        private static Task StaySilentAsync(TestClock clock, CancellationToken ct)
        {
            clock.Advance(RegistrySession.IdleTimeout);
            return Until.CancelledAsync(ct);
        }

        private Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            string? authorization = request.Headers.Authorization?.ToString();
            lock (_requests)
                _requests.Add((request.Method.Method, path));
            if (authorization is not null)
                lock (Authorizations)
                    Authorizations.Add($"{path} {authorization}");
            if (path == "/token")
            {
                TokenQuery = request.RequestUri?.Query;
                bool refused = Login is not null && authorization != Login;
                return Task.FromResult(
                    new HttpResponseMessage(refused ? HttpStatusCode.Unauthorized : TokenStatus)
                    {
                        Content = new StringContent(TokenReply ?? $"{{\"token\":\"{Token}\"}}"),
                    }
                );
            }
            string? needed = Token is null ? Login : $"Bearer {Token}";
            if (needed is not null && authorization != needed)
            {
                HttpResponseMessage challenge = new(HttpStatusCode.Unauthorized);
                challenge.Headers.WwwAuthenticate.ParseAdd(
                    Challenge ?? (Token is null ? "Basic realm=\"r\"" : $"Bearer realm=\"{Realm}\"")
                );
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
                || (
                    IgnoresReferences
                    && path.StartsWith("/v2/test/manifests/", StringComparison.Ordinal)
                )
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
            if (_listed.TryGetValue(path.Split('/')[^1], out byte[]? listed))
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(listed),
                    }
                );
            const string blobs = "/v2/test/blobs/";
            if (
                path.StartsWith(blobs, StringComparison.Ordinal)
                && _blobs.TryGetValue(path[blobs.Length..], out byte[]? blob)
            )
            {
                if (StallsNextDownload)
                {
                    StallsNextDownload = false;
                    return Task.FromResult(
                        new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StreamContent(new StallingStream(blob, _clock)),
                        }
                    );
                }
                bool isLayer = blob[0] != (byte)'{';
                bool breaks = BreakDownloads > 0 || ((BreaksLayers || BreaksNextLayer) && isLayer);
                if (isLayer)
                    BreaksNextLayer = false;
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

        /// <summary>Gives half the bytes, then nothing more.</summary>
        private sealed class StallingStream(byte[] data, TestClock clock)
            : MemoryStream(data[..(data.Length / 2)])
        {
            public override async ValueTask<int> ReadAsync(
                Memory<byte> buffer,
                CancellationToken cancellationToken = default
            )
            {
                int n = await base.ReadAsync(buffer, cancellationToken);
                if (n == 0)
                    await StaySilentAsync(clock, cancellationToken);
                return n;
            }
        }

        /// <summary>Gives half the bytes, then fails as a dropped connection does.</summary>
        private sealed class BreakingStream(byte[] data) : MemoryStream(data[..(data.Length / 2)])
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
