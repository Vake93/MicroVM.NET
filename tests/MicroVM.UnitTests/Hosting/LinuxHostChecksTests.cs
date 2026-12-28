namespace MicroVM.UnitTests.Hosting;

/// <summary>The messages a user sees when a Linux host can't run VMs. Facts are simulated, so this runs on any OS.</summary>
public class LinuxHostChecksTests
{
    private static readonly LinuxHostFacts Good = new(
        IsSupportedCpu: true,
        KvmAccess.Available,
        "alice"
    );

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

    /// <summary>The device file can exist while virtualization is off in the firmware; opening it then fails.</summary>
    [Fact]
    public void AKvmDeviceThatDoesNotOpenIsReported()
    {
        HostCheck c = LinuxHostChecks.Evaluate(Good with { Kvm = KvmAccess.Unusable });
        Assert.False(c.CanRun);
        Assert.Contains("can't be opened", c.Reason, StringComparison.Ordinal);
        Assert.Contains("firmware", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OtherCpusAreRejected()
    {
        HostCheck c = LinuxHostChecks.Evaluate(Good with { IsSupportedCpu = false });
        Assert.False(c.CanRun);
        Assert.Contains("x64 or arm64", c.Reason, StringComparison.Ordinal);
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
        Assert.Equal(f.IsSupportedCpu && f.Kvm == KvmAccess.Available, c.CanRun);
    }

    [Fact]
    public void NestedVirtualizationNeedsX64AndTheNestedParameter()
    {
        HostCheck on = LinuxHostChecks.Evaluate(
            Good with
            {
                IsX64 = true,
                NestedModule = "kvm_amd",
                NestedOn = true,
            }
        );
        Assert.True(on.NestedVirtualization);
        Assert.Null(on.NestedVirtualizationReason);

        HostCheck off = LinuxHostChecks.Evaluate(
            Good with
            {
                IsX64 = true,
                NestedModule = "kvm_intel",
                NestedOn = false,
            }
        );
        Assert.True(off.CanRun);
        Assert.False(off.NestedVirtualization);
        Assert.Contains(
            "sudo modprobe -r kvm_intel && sudo modprobe kvm_intel nested=1",
            off.NestedVirtualizationReason,
            StringComparison.Ordinal
        );

        HostCheck arm = LinuxHostChecks.Evaluate(Good with { NestedOn = true });
        Assert.False(arm.NestedVirtualization);
        Assert.Contains("x64", arm.NestedVirtualizationReason, StringComparison.Ordinal);
    }
}
