namespace MicroVM.VmTests;

/// <summary>Ctrl+C in a console app shuts the VM down cleanly.</summary>
[Trait("Category", "Vm")]
public class CtrlCTests
{
    [Fact]
    public async Task CtrlCInAConsoleAppStopsTheVmCleanly()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        HashSet<string> dirsBefore = LifecycleTests.RunDirectories();

        // A guest process that exits cleanly on SIGTERM.
        using ConsoleVmApp run = await ConsoleVmApp.StartAsync(
            ct,
            ["alpine", "--", "sh", "-c", "trap 'exit 0' TERM; while :; do sleep 0.05; done"]
        );
        await run.WaitForLogAsync("Ready.", TimeSpan.FromMinutes(2), ct);
        using Process openvmm = Assert.Single(HostDriver.OpenVmmProcessesUnder(run.Id));

        int exitCode = await run.PressCtrlCAndWaitForExitAsync(ct);

        // The app stopped the VM and exited cleanly, and nothing was left behind.
        Assert.True(exitCode == 0, $"Exit code {exitCode}. Log:\n{run.Log}");
        Assert.Contains("Ctrl+C: stopping the VM", run.Log, StringComparison.Ordinal);
        Assert.Contains("Stopped.", run.Log, StringComparison.Ordinal);
        Assert.True(
            openvmm.WaitForExit(TimeSpan.FromSeconds(5)),
            "openvmm is still running after the app exited."
        );
        Assert.Empty(LifecycleTests.RunDirectories().Except(dirsBefore));
    }
}
