using System.Runtime.Versioning;

namespace MicroVM.UnitTests.Hosting;

/// <summary>
/// Which host paths can be shared on Windows (SPEC section 10). Uses the real file system. Each test skips itself
/// on other hosts; the attribute only quiets the platform analyzer.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsShareRootTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("microvm-share-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static void SkipUnlessWindows() =>
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows host platform.");

    [Fact]
    public void FullPathIsReturnedWithoutATrailingSeparator()
    {
        SkipUnlessWindows();
        Assert.Equal(_dir, new WindowsHostPlatform().ResolveShareRoot(_dir + "\\"));
    }

    [Fact]
    public void RelativePathsResolveAgainstTheCurrentDirectory()
    {
        SkipUnlessWindows();
        string relative = Path.GetRelativePath(Environment.CurrentDirectory, _dir);
        // The drive letter takes the current directory's case, which depends on the shell ("c:" from Git Bash).
        Assert.Equal(_dir, new WindowsHostPlatform().ResolveShareRoot(relative), ignoreCase: true);
    }

    [Fact]
    public void LongPathsAndTheirExtendedFormWork()
    {
        SkipUnlessWindows();
        string deep = _dir;
        while (deep.Length < 300)
            deep = Path.Combine(deep, new string('d', 40));
        Directory.CreateDirectory(deep);
        WindowsHostPlatform platform = new();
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
        SkipUnlessWindows();
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            new WindowsHostPlatform().ResolveShareRoot(path)
        );
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingFoldersAndFilesAreRejected()
    {
        SkipUnlessWindows();
        WindowsHostPlatform platform = new();
        string missing = Path.Combine(_dir, "missing");
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            platform.ResolveShareRoot(missing)
        );
        Assert.Contains("does not exist", e.Message, StringComparison.Ordinal);

        string file = Path.Combine(_dir, "file.txt");
        File.WriteAllText(file, "x");
        e = Assert.Throws<ArgumentException>(() => platform.ResolveShareRoot(file));
        Assert.Contains("is a file", e.Message, StringComparison.Ordinal);
    }
}
