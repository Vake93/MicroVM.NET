using MicroVM.Hosting;

namespace MicroVM.UnitTests.Hosting;

/// <summary>
/// Which host paths can be shared on Windows (SPEC section 10). Uses the real file system. Each test skips itself
/// on other hosts; the attribute only tells the platform analyzer, which doesn't see guards inside lambdas.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsShareRootTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("microvm-share-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void FullPathIsReturnedWithoutATrailingSeparator()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows host platform.");
            return;
        }
        Assert.Equal(_dir, new WindowsHostPlatform().ResolveShareRoot(_dir + "\\"));
    }

    [Fact]
    public void RelativePathsResolveAgainstTheCurrentDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows host platform.");
            return;
        }
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, _dir);
        Assert.Equal(_dir, new WindowsHostPlatform().ResolveShareRoot(relative));
    }

    [Fact]
    public void LongPathsAndTheirExtendedFormWork()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows host platform.");
            return;
        }
        var deep = _dir;
        while (deep.Length < 300)
            deep = Path.Combine(deep, new string('d', 40));
        Directory.CreateDirectory(deep);
        var platform = new WindowsHostPlatform();
        Assert.Equal(deep, platform.ResolveShareRoot(deep));
        Assert.Equal(deep, platform.ResolveShareRoot(@"\\?\" + deep));
    }

    [Theory]
    [InlineData(@"\\server\share\folder", "network or device path")]
    [InlineData(@"\\?\UNC\server\share", "network or device path")]
    [InlineData(@"\\.\PhysicalDrive0", "network or device path")]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\", "network or device path")]
    [InlineData("", "empty")]
    [InlineData("   ", "empty")]
    public void UnsupportedPathsAreRejected(string path, string message)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows host platform.");
            return;
        }
        var e = Assert.Throws<ArgumentException>(() =>
            new WindowsHostPlatform().ResolveShareRoot(path)
        );
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingFoldersAndFilesAreRejected()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows host platform.");
            return;
        }
        var platform = new WindowsHostPlatform();
        var missing = Path.Combine(_dir, "missing");
        var e = Assert.Throws<ArgumentException>(() => platform.ResolveShareRoot(missing));
        Assert.Contains("does not exist", e.Message, StringComparison.Ordinal);

        var file = Path.Combine(_dir, "file.txt");
        File.WriteAllText(file, "x");
        e = Assert.Throws<ArgumentException>(() => platform.ResolveShareRoot(file));
        Assert.Contains("is a file", e.Message, StringComparison.Ordinal);
    }
}
