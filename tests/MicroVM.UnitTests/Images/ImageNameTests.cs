namespace MicroVM.UnitTests.Images;

public class ImageNameTests
{
    [Theory]
    [InlineData("alpine", "docker.io", "library/alpine", "latest")]
    [InlineData("nginx:alpine", "docker.io", "library/nginx", "alpine")]
    [InlineData("docker.io/library/nginx:alpine", "docker.io", "library/nginx", "alpine")]
    [InlineData("index.docker.io/user/app", "docker.io", "user/app", "latest")]
    [InlineData("registry-1.docker.io/user/app", "docker.io", "user/app", "latest")]
    [InlineData("docker.io/alpine", "docker.io", "library/alpine", "latest")]
    [InlineData("Docker.io/alpine", "docker.io", "library/alpine", "latest")]
    [InlineData("INDEX.docker.io/alpine", "docker.io", "library/alpine", "latest")]
    [InlineData("Registry-1.Docker.IO/user/app", "docker.io", "user/app", "latest")]
    [InlineData("ghcr.io/app", "ghcr.io", "app", "latest")] // "library/" is Docker Hub's alone
    [InlineData("user/app:1.0", "docker.io", "user/app", "1.0")]
    [InlineData("ghcr.io/org/team/app:v2", "ghcr.io", "org/team/app", "v2")]
    [InlineData("localhost:5000/app", "localhost:5000", "app", "latest")]
    [InlineData("localhost/app:x", "localhost", "app", "x")]
    [InlineData("my-host.lan:65535/app", "my-host.lan:65535", "app", "latest")]
    [InlineData(
        "mcr.microsoft.com/dotnet/runtime:10.0",
        "mcr.microsoft.com",
        "dotnet/runtime",
        "10.0"
    )]
    public void ParsesReferences(string input, string registry, string repo, string tag)
    {
        ImageName n = ImageName.Parse(input);
        Assert.Equal(registry, n.Registry);
        Assert.Equal(repo, n.Repository);
        Assert.Equal(tag, n.Tag);
        Assert.Null(n.Digest);
    }

    [Fact]
    public void ParsesDigest()
    {
        string d = "sha256:" + new string('a', 64);
        ImageName n = ImageName.Parse("alpine@" + d);
        Assert.Equal(d, n.Digest.ToString());
        Assert.Null(n.Tag);
        Assert.Equal(d, n.Reference);
    }

    [Fact]
    public void DockerHubUsesItsApiHost() =>
        Assert.Equal("registry-1.docker.io", ImageName.Parse("alpine").ApiHost);

    [Theory]
    [InlineData("")]
    [InlineData("UPPER/case")]
    [InlineData("alpine:")]
    [InlineData("alpine@sha256:short")]
    [InlineData("alpine@md5:" + "0123456789abcdef0123456789abcdef")]
    [InlineData("a b")]
    [InlineData("alpine:bad/tag")]
    [InlineData("./image.tar")]
    [InlineData("a..b/x")]
    [InlineData("-a.b/x")]
    [InlineData("ghcr.io./x")]
    [InlineData("localhost:0/x")]
    [InlineData("localhost:65536/x")]
    [InlineData("localhost:/x")]
    public void RejectsInvalid(string input) =>
        Assert.Throws<ImagePipelineException>(() => ImageName.Parse(input));

    [Theory]
    [InlineData("./image.tar", true)]
    [InlineData("/tmp/image.tar", true)]
    [InlineData(@"C:\image.tar", true)]
    [InlineData("alpine:", false)]
    public void APathInsteadOfANamePointsToFromArchive(string input, bool hint)
    {
        ImagePipelineException e = Assert.Throws<ImagePipelineException>(() =>
            ImageName.Parse(input)
        );
        Assert.Equal(hint, e.Message.Contains("ImageRef.FromArchive", StringComparison.Ordinal));
    }

    [Fact]
    public void ParsesBearerChallengeWithCommasInQuotes()
    {
        Dictionary<string, string> p = RegistryClient.ParseChallenge(
            "realm=\"https://auth.docker.io/token\",service=\"registry.docker.io\",scope=\"repository:library/a:pull,push\""
        );
        Assert.Equal("https://auth.docker.io/token", p["realm"]);
        Assert.Equal("registry.docker.io", p["service"]);
        Assert.Equal("repository:library/a:pull,push", p["scope"]);
    }
}
