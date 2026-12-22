namespace MicroVM.UnitTests.Hosting;

/// <summary>The messages a user sees when a Linux host can't run VMs. Facts are simulated, so this runs on any OS.</summary>
public class LinuxHostChecksTests
{
    static readonly LinuxHostFacts Good = new(IsX64: true, KvmAccess.Available, "alice");

    [Fact]
    public void ReadyHostCanRun()
    {
        HostCheck c = LinuxHostChecks.Evaluate(Good);
        Assert.True(c.CanRun);
        Assert.Null(c.Reason);
        Assert.True(c.Shares);
    }

    [Fact]
    public void NoKvmDeviceSaysToTurnOnVirtualization()
    {
        HostCheck c = LinuxHostChecks.Evaluate(Good with { Kvm = KvmAccess.Missing });
        Assert.False(c.CanRun);
        Assert.Contains("/dev/kvm does not exist", c.Reason, StringComparison.Ordinal);
        Assert.Contains("nested virtualization", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NoAccessToKvmGivesTheGroupCommandForThisUser()
    {
        HostCheck c = LinuxHostChecks.Evaluate(Good with { Kvm = KvmAccess.AccessDenied });
        Assert.False(c.CanRun);
        Assert.Contains("sudo usermod -aG kvm alice", c.Reason, StringComparison.Ordinal);
        Assert.Contains("log in again", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Arm64IsRejectedForNow()
    {
        HostCheck c = LinuxHostChecks.Evaluate(Good with { IsX64 = false });
        Assert.False(c.CanRun);
        Assert.Contains("x64", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ThisMachineReportsRealFacts()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Linux only.");
            return;
        }
        LinuxHostFacts f = LinuxHostPlatform.GatherFacts();
        HostCheck c = LinuxHostChecks.Evaluate(f);
        Assert.Equal(f.IsX64 && f.Kvm == KvmAccess.Available, c.CanRun);
    }
}
