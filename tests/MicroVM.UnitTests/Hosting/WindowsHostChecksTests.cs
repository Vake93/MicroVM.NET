namespace MicroVM.UnitTests.Hosting;

/// <summary>The messages a user sees when the host can't run VMs. Facts are simulated, so this runs on any OS.</summary>
public class WindowsHostChecksTests
{
    private static readonly WindowsHostFacts Good = new(
        Build: 26300,
        IsX64: true,
        WhpDllPresent: true,
        HypervisorPresent: true,
        FirmwareVirtualizationEnabled: true
    );

    [Fact]
    public void ReadyHostCanRun()
    {
        HostCheck c = WindowsHostChecks.Evaluate(Good);
        Assert.True(c.CanRun);
        Assert.Null(c.Reason);
    }

    [Fact]
    public void HypervisorPlatformOffSaysHowToTurnItOn()
    {
        // With the feature off, WinHvPlatform.dll is absent.
        HostCheck c = WindowsHostChecks.Evaluate(
            Good with
            {
                WhpDllPresent = false,
                HypervisorPresent = false,
            }
        );
        Assert.False(c.CanRun);
        Assert.Contains(
            "Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -All",
            c.Reason,
            StringComparison.Ordinal
        );
        Assert.Contains("Administrator", c.Reason, StringComparison.Ordinal);
        Assert.Contains("restart", c.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnabledButNotRestartedSaysToRestart()
    {
        HostCheck c = WindowsHostChecks.Evaluate(Good with { HypervisorPresent = false });
        Assert.False(c.CanRun);
        Assert.Contains("restart Windows", c.Reason, StringComparison.Ordinal);
        Assert.Contains(WindowsHostChecks.EnableWhpCommand, c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void FirmwareVirtualizationOffSaysSo()
    {
        HostCheck c = WindowsHostChecks.Evaluate(
            Good with
            {
                HypervisorPresent = false,
                FirmwareVirtualizationEnabled = false,
            }
        );
        Assert.False(c.CanRun);
        Assert.Contains("firmware", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Windows10IsRejected()
    {
        HostCheck c = WindowsHostChecks.Evaluate(Good with { Build = 19045 });
        Assert.False(c.CanRun);
        Assert.Contains("Windows 11", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ArmIsRejected()
    {
        HostCheck c = WindowsHostChecks.Evaluate(Good with { IsX64 = false });
        Assert.False(c.CanRun);
        Assert.Contains("x64", c.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ThisMachineReportsRealFacts()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows only.");
            return;
        }
        WindowsHostFacts f = WindowsHostPlatform.GatherFacts();
        Assert.True(f.Build > 0);
        // If the DLL loads, the capability query ran; whatever it says, the evaluation must be consistent.
        HostCheck c = WindowsHostChecks.Evaluate(f);
        Assert.Equal(
            f.Build >= 22000 && f.IsX64 && f.WhpDllPresent && f.HypervisorPresent,
            c.CanRun
        );
    }

    [Fact]
    public void NestedVirtualizationFollowsTheProbe()
    {
        HostCheck on = WindowsHostChecks.Evaluate(Good with { NestedVirtualization = true });
        Assert.True(on.NestedVirtualization);
        Assert.Null(on.NestedVirtualizationReason);

        HostCheck off = WindowsHostChecks.Evaluate(Good);
        Assert.True(off.CanRun);
        Assert.False(off.NestedVirtualization);
        Assert.Contains(
            "ExposeVirtualizationExtensions",
            off.NestedVirtualizationReason,
            StringComparison.Ordinal
        );
    }
}
