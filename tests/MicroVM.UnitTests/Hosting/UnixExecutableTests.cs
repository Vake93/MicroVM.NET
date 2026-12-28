using System.Runtime.Versioning;

namespace MicroVM.UnitTests.Hosting;

/// <summary>
/// openvmm can arrive without execute permission, for example from git, and the Linux and macOS hosts add it before
/// starting openvmm.
/// </summary>
public class UnixExecutableTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();

    public void Dispose() => File.Delete(_file);

    [Fact]
    [SupportedOSPlatform("linux")] // for the analyzer; the guard below skips it elsewhere
    [SupportedOSPlatform("macos")]
    public void AFileWithoutExecutePermissionGetsItForWhoeverCanReadIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        // rw-r--r--, as NuGet extracts a package file.
        File.SetUnixFileMode(
            _file,
            UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead
                | UnixFileMode.OtherRead
        );

        UnixHost.EnsureExecutable(_file);

        // rwxr-xr-x, as chmod +x gives.
        Assert.Equal(
            UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherExecute,
            File.GetUnixFileMode(_file)
        );
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public void AnExecutableFileIsLeftAlone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes.");
        UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        File.SetUnixFileMode(_file, ownerOnly);

        UnixHost.EnsureExecutable(_file);

        Assert.Equal(ownerOnly, File.GetUnixFileMode(_file));
    }
}
