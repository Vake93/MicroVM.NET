namespace MicroVM.UnitTests;

/// <summary>LinuxVmOptions.KernelArguments and RuntimeDirectory (no environment variables change behaviour).</summary>
public sealed class BootOptionsTests : IDisposable
{
    readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "microvm-boot-" + Guid.NewGuid().ToString("N")
    );

    public BootOptionsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void NoExtraArgumentsGiveOurCommandLine() =>
        Assert.Equal(VmBoot.KernelCmdline, VmBoot.BuildCmdline([]));

    [Fact]
    public void ExtraArgumentsFollowOurs() =>
        Assert.Equal(
            VmBoot.KernelCmdline + " microvm.shell loglevel=7",
            VmBoot.BuildCmdline(["microvm.shell", "loglevel=7"])
        );

    [Theory]
    [InlineData("")]
    [InlineData("loglevel=7 debug")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    public void ArgumentsWithWhitespaceOrControlCharactersAreRejected(string arg)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            VmBoot.BuildCmdline(["loglevel=7", arg])
        );
        Assert.Equal(nameof(LinuxVmOptions.KernelArguments), e.ParamName);
    }

    [Fact]
    public void RuntimeDirectoryIsUsedWhenItHasTheFiles()
    {
        foreach (string name in new[] { "openvmm.exe", "vmlinux", "init" })
            File.WriteAllBytes(Path.Combine(_dir, name), [1]);
        RuntimeAssets assets = RuntimeAssets.Locate(_dir);
        Assert.Equal(Path.Combine(_dir, "openvmm.exe"), assets.OpenVmm);
        Assert.Equal(Path.Combine(_dir, "vmlinux"), assets.Kernel);
        Assert.Equal(Path.Combine(_dir, "init"), assets.Agent);
    }

    [Fact]
    public void ARuntimeDirectoryWithoutTheFilesFailsWithoutLookingElsewhere()
    {
        File.WriteAllBytes(Path.Combine(_dir, "openvmm.exe"), [1]);
        LinuxVmException e = Assert.Throws<LinuxVmException>(() => RuntimeAssets.Locate(_dir));
        Assert.Contains(_dir, e.Message, StringComparison.Ordinal);
        Assert.Contains("RuntimeDirectory", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("microvm-runtime", e.Message, StringComparison.Ordinal);
    }
}
