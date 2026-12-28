namespace MicroVM.UnitTests.Hosting;

/// <summary>The messages a user sees when a Mac can't run VMs. Facts are simulated, so this runs on any OS.</summary>
public class MacHostChecksTests
{
    private static readonly MacHostFacts Good = new(
        IsArm64: true,
        Translated: false,
        new Version(26, 2),
        HypervisorSupported: true
    );

    [Fact]
    public void ReadyMacCanRunWithSharesButNoNestedVirtualization()
    {
        HostCheck c = MacHostChecks.Evaluate(Good);
        Assert.True(c.CanRun);
        Assert.Null(c.Reason);
        Assert.True(c.Shares);
        Assert.False(c.PciPassthrough);
        Assert.False(c.NestedVirtualization);
        Assert.NotNull(c.NestedVirtualizationReason);
    }

    [Fact]
    public void IntelMacIsRefused()
    {
        HostCheck c = MacHostChecks.Evaluate(Good with { IsArm64 = false });
        Assert.False(c.CanRun);
        Assert.Contains("Apple silicon", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void X64AppUnderRosettaIsToldToRunAsArm64()
    {
        HostCheck c = MacHostChecks.Evaluate(Good with { IsArm64 = false, Translated = true });
        Assert.False(c.CanRun);
        Assert.Contains("Rosetta", c.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Intel", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OldMacOsNamesBothVersions()
    {
        HostCheck c = MacHostChecks.Evaluate(Good with { OsVersion = new Version(12, 7, 6) });
        Assert.False(c.CanRun);
        Assert.Contains("macOS 13 or later", c.Reason, StringComparison.Ordinal);
        Assert.Contains("12.7.6", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NoHypervisorSaysSo()
    {
        HostCheck c = MacHostChecks.Evaluate(Good with { HypervisorSupported = false });
        Assert.False(c.CanRun);
        Assert.Contains("kern.hv_support", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ThisMacMatchesItsFacts()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        if (!OperatingSystem.IsMacOS())
            return;
        MacHostFacts f = MacHostPlatform.GatherFacts();
        HostCheck c = MacHostChecks.Evaluate(f);
        Assert.Equal(
            f.IsArm64 && f.HypervisorSupported && f.OsVersion >= MacHostChecks.MinimumVersion,
            c.CanRun
        );
    }
}
