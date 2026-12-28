using System.Diagnostics;
using System.Net.Sockets;
using MicroVM.Agent;

namespace MicroVM.UnitTests;

public class SharePlanTests
{
    /// <summary>Accepts any path and records what it was asked; host checks are tested per platform.</summary>
    private sealed class FakeHost : IHostPlatform
    {
        public List<string> Resolved { get; } = [];
        public Func<string, string> Resolve { get; init; } = p => "/host" + p;

        public HostCheck CheckHost() => new(true, null, true, false);

        public string RuntimeId => throw new NotSupportedException();

        public string OpenVmmFileName => throw new NotSupportedException();

        public long TotalMemoryBytes => throw new NotSupportedException();

        public void CreateUserDirectory(string path) => throw new NotSupportedException();

        public Socket CreateTcpSocket(AddressFamily family) => throw new NotSupportedException();

        public string? DescribePortError(SocketError error) => throw new NotSupportedException();

        public string CreatePrivateDirectory() => throw new NotSupportedException();

        public HostTempFile CreateTempFile(string directory, long size) =>
            throw new NotSupportedException();

        public Process StartContained(ProcessStartInfo startInfo, string? tempFilePath) =>
            throw new NotSupportedException();

        public string GetShareMountOptions(string hostPath, bool readOnly) => "";

        public string GetShareRootForVmm(string hostPath) => hostPath;

        public IHostConsole? OpenRawConsole() => null;

        public IHostInput OpenStandardInput() => throw new NotSupportedException();

        public string ResolveShareRoot(string hostPath)
        {
            Resolved.Add(hostPath);
            return Resolve(hostPath);
        }
    }

    [Fact]
    public void NoSharesMeansNoDevices() =>
        Assert.Same(SharePlan.Planned.None, SharePlan.Create([], new FakeHost()));

    /// <summary>Validates shares the way every start does, without a host.</summary>
    private static void Validate(IList<Share> shares) =>
        new LinuxVmOptions { Image = "alpine", Shares = shares }.Validate();

    [Fact]
    public void EachShareGetsATagADeviceAndAMount()
    {
        FakeHost host = new();
        SharePlan.Planned plan = SharePlan.Create(
            [new("/a", "/srv/a"), new("/b", "/data") { ReadOnly = true }],
            host
        );
        Assert.Equal(["/a", "/b"], host.Resolved);
        Assert.Equal(
            [new VmShare("s0", "/host/a", false), new VmShare("s1", "/host/b", true)],
            plan.Devices
        );
        Assert.Equal(2, plan.Mounts.Count);
        Assert.All(plan.Mounts, m => Assert.Equal(MountKind.Virtiofs, m.Kind));
        Assert.Equal(["s0", "s1"], plan.Mounts.Select(m => m.Tag));
        Assert.Equal(["/srv/a", "/data"], plan.Mounts.Select(m => m.GuestPath));
        Assert.Equal([false, true], plan.Mounts.Select(m => m.ReadOnly));
    }

    [Theory]
    [InlineData("/data", "/data")]
    [InlineData("/data/", "/data")]
    [InlineData("//srv///a/", "/srv/a")]
    [InlineData("/srv/./a", "/srv/a")]
    [InlineData("/ünïcødé/路径", "/ünïcødé/路径")]
    public void GuestPathsAreNormalized(string given, string expected) =>
        Assert.Equal(expected, Share.NormalizeGuestPath(given, 0));

    [Theory]
    [InlineData(null, "is empty")]
    [InlineData("", "is empty")]
    [InlineData("data", "must be absolute")]
    [InlineData("C:\\data", "must be absolute")]
    [InlineData("/", "can't be /")]
    [InlineData("/./", "can't be /")]
    [InlineData("/srv/../etc", "'..'")]
    [InlineData("/a\0b", "NUL")]
    public void BadGuestPathsAreRejected(string? given, string message)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            Share.NormalizeGuestPath(given, 3)
        );
        Assert.Contains("Shares[3]", e.Message, StringComparison.Ordinal);
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
        Assert.Equal(nameof(LinuxVmOptions.Shares), e.ParamName);
    }

    [Fact]
    public void ValidateChecksEachGuestPath()
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            Validate([new("/a", "/data"), new("/b", "relative")])
        );
        Assert.Contains(
            "Shares[1]: guest path 'relative' must be absolute",
            e.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void DuplicateGuestPathsAreRejectedAfterNormalizing()
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            Validate([new("/a", "/data"), new("/b", "/data/")])
        );
        Assert.Contains("Shares[1]", e.Message, StringComparison.Ordinal);
        Assert.Contains(
            "/data is used by more than one share",
            e.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void GuestPathsAreCaseSensitive()
    {
        Share[] shares = [new("/a", "/data"), new("/b", "/Data")];
        Validate(shares);
        Assert.Equal(2, SharePlan.Create(shares, new FakeHost()).Devices.Count);
    }

    [Fact]
    public void NestedGuestPathsAreAllowed()
    {
        Share[] shares = [new("/a", "/srv"), new("/b", "/srv/inner")];
        Validate(shares);
        Assert.Equal(2, SharePlan.Create(shares, new FakeHost()).Mounts.Count);
    }

    [Fact]
    public void HostPathErrorsNameTheShare()
    {
        FakeHost host = new()
        {
            Resolve = p => throw new ArgumentException($"The folder '{p}' does not exist."),
        };
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            SharePlan.Create([new("/missing", "/data")], host)
        );
        Assert.StartsWith(
            "Shares[0]: The folder '/missing' does not exist.",
            e.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void NullEntryIsRejected()
    {
        // A caller ignoring nullable annotations: an array whose only element is null.
        IList<Share> shares = (IList<Share>)Array.CreateInstance(typeof(Share), 1);
        ArgumentException e = Assert.Throws<ArgumentException>(() => Validate(shares));
        Assert.Contains("Shares[0] is null", e.Message, StringComparison.Ordinal);
        Assert.Equal(nameof(LinuxVmOptions.Shares), e.ParamName);
    }
}
