using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MicroVM.UnitTests;

/// <summary>LinuxVmOptions.ImageCacheDirectory: a folder that the app chooses, anywhere on the machine.</summary>
public sealed class ImageCacheDirectoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("microvm-cachedir-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ThePathIsMadeFullAndNeedNotExist()
    {
        Assert.Null(VmBoot.ResolveImageCache(null));
        string missing = Path.Combine(_dir, "a", "b");
        Assert.Equal(missing, VmBoot.ResolveImageCache(missing));
        Assert.False(Directory.Exists(missing));
        Assert.Equal(Path.GetFullPath("cache"), VmBoot.ResolveImageCache("cache"));
    }

    [Fact]
    public void AnEmptyPathOrAFileIsRefused()
    {
        string file = Path.Combine(_dir, "file");
        File.WriteAllText(file, "");
        foreach (string path in new[] { "", " ", "a\0b", file })
            Assert.Equal(
                nameof(LinuxVmOptions.ImageCacheDirectory),
                Assert.Throws<ArgumentException>(() => VmBoot.ResolveImageCache(path)).ParamName
            );
    }

    [Fact]
    public void AMissingFolderIsCreatedClosedToOtherUsers()
    {
        string root = Path.Combine(_dir, "new", "cache");
        _ = new BlobStore(root, HostPlatforms.Current.CreateClosedDirectory);
        if (OperatingSystem.IsWindows())
            AssertClosedOnWindows(root);
        else
            Assert.Equal((UnixFileMode)0x1C0, File.GetUnixFileMode(root)); // 0700
    }

    /// <summary>The app chose it, and may keep other files in it.</summary>
    [Fact]
    public void AFolderThatExistsKeepsItsPermissions()
    {
        string root = Path.Combine(_dir, "shared");
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(root, (UnixFileMode)0x1F8); // 0770
        string before = Permissions(root);
        _ = new BlobStore(root, HostPlatforms.Current.CreateClosedDirectory);
        Assert.Equal(before, Permissions(root));
    }

    /// <summary>The folder may have had a tmp folder with the app's own files in it.</summary>
    [Fact]
    public void OnlyOurOwnOldTemporaryFilesAreDeleted()
    {
        BlobStore store = new(_dir, HostPlatforms.Current.CreateClosedDirectory);
        string stale = store.NewTempPath();
        string staleLayer = store.NewTempPath(".tar");
        string recent = store.NewTempPath(".img");
        string id = Guid.NewGuid().ToString("N");
        string[] theirs =
        [
            .. new[] { "report.txt", id, id + ".json", id + ".tar", "microvm-notes.txt" }.Select(
                name => Path.Combine(store.TempDir, name)
            ),
        ];
        foreach (string path in (string[])[stale, staleLayer, recent, .. theirs])
            File.WriteAllText(path, "");
        foreach (string path in (string[])[stale, staleLayer, .. theirs])
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromDays(3));

        store.DeleteStaleTempFiles();
        Assert.Equal(
            theirs.Append(recent).Order(StringComparer.Ordinal),
            Directory.GetFiles(store.TempDir).Order(StringComparer.Ordinal)
        );
    }

    private static string Permissions(string path) =>
        OperatingSystem.IsWindows()
            ? new DirectoryInfo(path)
                .GetAccessControl()
                .GetSecurityDescriptorSddlForm(AccessControlSections.Access)
            : File.GetUnixFileMode(path).ToString();

    [SupportedOSPlatform("windows")]
    private static void AssertClosedOnWindows(string path)
    {
        DirectorySecurity security = new DirectoryInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected); // nothing inherited from the parent
        using WindowsIdentity user = WindowsIdentity.GetCurrent();
        SecurityIdentifier?[] expected =
        [
            user.User,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        ];
        Assert.Equal(
            expected.Select(sid => sid?.Value).Order(StringComparer.Ordinal),
            security
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Select(rule => rule.IdentityReference.Value)
                .Order(StringComparer.Ordinal)
        );
    }
}
