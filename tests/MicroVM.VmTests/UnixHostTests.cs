using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.VmTests;

/// <summary>How a running VM looks from a Linux or macOS host.</summary>
[Trait("Category", "Vm")]
[Trait("Host", "Linux")]
[Trait("Host", "macOS")]
public class UnixHostTests
{
    [Fact]
    public async Task OpenVmmRunsInItsOwnProcessGroup()
    {
        RequireUnixVm();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(2));
        await using LinuxVm vm = await StartAsync(ct);
        using Process openvmm = Assert.Single(
            HostDriver.OpenVmmProcessesUnder(Environment.ProcessId)
        );

        // openvmm leads its own process group (patch 0002), so a terminal's Ctrl+C, sent to the app's group,
        // reaches only the app, which then stops the VM cleanly.
        Assert.Equal(openvmm.Id, ProcessGroupOf(openvmm.Id));
        Assert.NotEqual(ProcessGroupOf(Environment.ProcessId), ProcessGroupOf(openvmm.Id));
    }

    [Fact]
    [SupportedOSPlatform("linux")] // for the analyzer; on Windows RequireUnixVm skips it
    [SupportedOSPlatform("macos")]
    public async Task TheRunDirectoryIsOnlyForTheUser()
    {
        RequireUnixVm();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(2));
        HashSet<string> before = RunFolders.Snapshot();
        await using LinuxVm vm = await StartAsync(ct);
        // Other tests' VMs may have started meanwhile; every VM's folder must be private.
        List<string> created = [.. RunFolders.Snapshot().Except(before)];
        Assert.NotEmpty(created);

        // It holds the vsock socket, and whoever can open that runs commands as root in the guest (SPEC section 11).
        foreach (string folder in created)
            try
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(folder)
                );
            }
            catch (IOException) { } // another test's VM, gone again
    }

    private static void RequireUnixVm()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(
            OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Linux and macOS host process and file modes."
        );
    }

    private static async Task<LinuxVm> StartAsync(CancellationToken ct) =>
        await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", StartMainProcess = false },
            ct
        );

    private static int ProcessGroupOf(int pid)
    {
        int group = getpgid(pid);
        return group >= 0
            ? group
            : throw new InvalidOperationException(
                $"getpgid({pid}) failed (errno {Marshal.GetLastPInvokeError()})."
            );
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getpgid(int pid);
}
