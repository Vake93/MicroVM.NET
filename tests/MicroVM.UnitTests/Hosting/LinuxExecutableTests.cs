using System.Runtime.Versioning;

namespace MicroVM.UnitTests.Hosting;

/// <summary>
/// M7: openvmm from the runtime package arrives without execute permission (NuGet doesn't keep Unix file modes), and
/// the Linux host adds it before starting openvmm.
/// </summary>
public class LinuxExecutableTests : IDisposable
{
    readonly string _file = Path.GetTempFileName();

    public void Dispose() => File.Delete(_file);

    [Fact]
    [SupportedOSPlatform("linux")] // for the analyzer; the guard below skips it elsewhere
    public void AFileWithoutExecutePermissionGetsItForWhoeverCanReadIt()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Unix file modes.");
        // rw-r--r--, as NuGet extracts a package file.
        File.SetUnixFileMode(
            _file,
            UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead
                | UnixFileMode.OtherRead
        );

        LinuxHostPlatform.EnsureExecutable(_file);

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
    public void AnExecutableFileIsLeftAlone()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Unix file modes.");
        UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        File.SetUnixFileMode(_file, ownerOnly);

        LinuxHostPlatform.EnsureExecutable(_file);

        Assert.Equal(ownerOnly, File.GetUnixFileMode(_file));
    }
}
