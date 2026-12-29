using System.Security.AccessControl;
using System.Security.Principal;

namespace MicroVM.UnitTests;

public sealed class TempDiskTests : IDisposable
{
    /// <summary>No other test makes a file of this size: see <see cref="Exists"/>.</summary>
    private const long Size = (1L << 30) + (3 << 20);

    private readonly string _dir = Directory.CreateTempSubdirectory("microvm-disk-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>
    /// On Windows the file is in the folder until it is closed. On Linux and macOS it never has a name for long.
    /// </summary>
    private string[] Files => Directory.GetFiles(_dir);

    /// <summary>
    /// On Linux and macOS the path is a descriptor number, which another test can get as soon as the disk is closed.
    /// Linux's /proc link names the file; on macOS only the size tells this file from another test's.
    /// </summary>
    private bool Exists(string path) =>
        OperatingSystem.IsLinux()
            ? new FileInfo(path).LinkTarget?.StartsWith(_dir, StringComparison.Ordinal) == true
            : new FileInfo(path) is { Exists: true, Length: Size };

    [Fact]
    public async Task TheFileHasTheFullSizeAndIsGoneAfterDispose()
    {
        TempDisk disk = await TempDisk.CreateAsync(Size, _dir, Ct);
        Assert.Equal(Size, disk.SizeBytes);
        string path;
        await using (TempDisk.Attachment vm = disk.Attach())
        {
            path = vm.Path;
            // As openvmm opens it: by path, while the library has it open.
            await using FileStream file = new(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete
            );
            Assert.Equal(Size, file.Length);
            byte[] magic = new byte[2];
            file.Position = 1024 + 0x38;
            await file.ReadExactlyAsync(magic, Ct);
            Assert.Equal([0x53, 0xEF], magic);
        }
        Assert.Equal(OperatingSystem.IsWindows() ? [path] : [], Files);

        await disk.DisposeAsync();
        await disk.DisposeAsync(); // does nothing
        Assert.Empty(Files);
        Assert.False(Exists(path));
    }

    [Fact]
    public async Task OneVmCanUseItAtATime()
    {
        await using TempDisk disk = await TempDisk.CreateAsync(Size, _dir, Ct);
        TempDisk.Attachment first = disk.Attach();
        InvalidOperationException e = Assert.Throws<InvalidOperationException>(() => disk.Attach());
        Assert.Contains("in use by another VM", e.Message, StringComparison.Ordinal);

        await first.DisposeAsync();
        await using TempDisk.Attachment second = disk.Attach();
        await first.DisposeAsync(); // the first VM, disposed again: the disk stays with the second
        Assert.Throws<InvalidOperationException>(() => disk.Attach());
    }

    [Fact]
    public async Task DisposedWhileInUseItIsDeletedWhenTheVmEnds()
    {
        TempDisk disk = await TempDisk.CreateAsync(Size, _dir, Ct);
        TempDisk.Attachment vm = disk.Attach();
        await disk.DisposeAsync();
        Assert.True(Exists(vm.Path));
        Assert.Throws<ObjectDisposedException>(() => disk.Attach());

        await vm.DisposeAsync();
        Assert.Empty(Files);
        Assert.False(Exists(vm.Path));
    }

    [Theory]
    [InlineData((64L << 20) - 1)]
    [InlineData((8L << 40) + 1)]
    [InlineData(-1)]
    public async Task ASizeOutOfRangeIsRejected(long size)
    {
        ArgumentOutOfRangeException e = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            TempDisk.CreateAsync(size, _dir, Ct)
        );
        Assert.Equal("sizeBytes", e.ParamName);
        Assert.Empty(Files);
    }

    [Fact]
    public async Task TheFolderMustExist()
    {
        string missing = Path.Combine(_dir, "missing");
        ArgumentException e = await Assert.ThrowsAsync<ArgumentException>(() =>
            TempDisk.CreateAsync(Size, missing, Ct)
        );
        Assert.Contains(missing, e.Message, StringComparison.Ordinal);
        Assert.Equal("directory", e.ParamName);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task WhenCancelledItLeavesNoFile()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TempDisk.CreateAsync(Size, _dir, new CancellationToken(canceled: true))
        );
        Assert.Empty(Files);
    }

    [Fact]
    public async Task WhenCancelledHalfwayItLeavesNoFile()
    {
        using CancellationTokenSource stop = new();
        TaskCompletionSource created = new();
        using FileSystemWatcher watcher = new(_dir);
        watcher.Created += (_, _) => created.TrySetResult();
        watcher.EnableRaisingEvents = true;
        // The largest takes longest to format.
        Task<TempDisk> creating = TempDisk.CreateAsync(Ext4Formatter.MaxSize, _dir, stop.Token);
        await Task.WhenAny(created.Task, creating); // on Linux the file never shows
        await stop.CancelAsync();
        try
        {
            await (await creating).DisposeAsync(); // it was faster
        }
        catch (OperationCanceledException) { }
        Assert.Empty(Files);
    }

    /// <summary>Otherwise someone else could put a file of their own in its place before openvmm opens it.</summary>
    [Fact]
    public async Task NobodyCanRemoveTheFileOnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "On Linux and macOS the file has no name.");
        await using TempDisk disk = await TempDisk.CreateAsync(Size, _dir, Ct);
        string path = Assert.Single(Files);
        Assert.Throws<IOException>(() => File.Delete(path));
        Assert.Throws<IOException>(() => File.Move(path, path + "x"));
    }

    [Fact]
    public async Task OnlyThisUserCanOpenTheFile()
    {
        await using TempDisk disk = await TempDisk.CreateAsync(Size, _dir, Ct);
        await using TempDisk.Attachment vm = disk.Attach();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(vm.Path)
            );
            return;
        }
        FileSecurity security = new FileInfo(vm.Path).GetAccessControl(
            AccessControlSections.Access
        );
        Assert.True(security.AreAccessRulesProtected); // nothing inherited from the folder
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        SecurityIdentifier[] allowed =
        [
            Require.NotNull(me.User),
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        ];
        foreach (
            FileSystemAccessRule rule in security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                typeof(SecurityIdentifier)
            )
        )
            Assert.Contains((SecurityIdentifier)rule.IdentityReference, allowed);
    }
}
