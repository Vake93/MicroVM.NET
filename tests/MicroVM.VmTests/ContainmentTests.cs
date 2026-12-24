namespace MicroVM.VmTests;

/// <summary>
/// Ending the .NET process the way Task Manager does (TerminateProcess) on Windows, or with SIGKILL on Linux,
/// leaves no openvmm process behind.
/// </summary>
[Trait("Category", "Vm")]
public class ContainmentTests
{
    [Fact]
    public async Task KillingTheHostProcessKillsOpenVmm()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));

        // Input is a pipe, so sh shows no prompt: a command's answer shows the guest is up.
        using PipedVmApp app = PipedVmApp.Start();
        await app.WriteLineAsync("echo READY-$((1+1))", ct);
        await app.WaitForOutputAsync("READY-2", ct);

        using Process openvmm = Assert.Single(HostDriver.OpenVmmProcessesUnder(app.Id));
        if (OperatingSystem.IsWindows())
            _ = openvmm.SafeHandle; // opened while it runs, so its exit code can be read later
        List<string> liveFolders = [.. RunFolders.Snapshot().Where(RunFolders.InUse)];

        try
        {
            await app.KillAsync(ct);

            Assert.True(
                openvmm.WaitForExit(TimeSpan.FromSeconds(10)),
                $"openvmm (pid {openvmm.Id}) was still running 10 s after its host process was killed."
            );
            // Linux gives an exit code only to the parent, which is gone.
            if (OperatingSystem.IsWindows())
                Assert.Equal(0, openvmm.ExitCode);
        }
        finally
        {
            if (!openvmm.HasExited)
                openvmm.Kill();
            // The killed app couldn't remove its VM's folder; other tests' leak checks would count it.
            RunFolders.DeleteDead(liveFolders);
        }
    }
}
