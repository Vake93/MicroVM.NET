using System.Runtime.Versioning;

namespace MicroVM.VmTests;

/// <summary>How a running VM looks from a Linux host.</summary>
[Trait("Category", "Vm")]
[Trait("Host", "Linux")]
public class LinuxHostTests
{
    [Fact]
    public async Task OpenVmmRunsInItsOwnProcessGroup()
    {
        RequireLinuxVm();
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
    [SupportedOSPlatform("linux")] // for the analyzer; on Windows RequireLinuxVm skips it
    public async Task TheRunDirectoryIsOnlyForTheUser()
    {
        RequireLinuxVm();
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

    static void RequireLinuxVm()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux host process and file modes.");
    }

    static async Task<LinuxVm> StartAsync(CancellationToken ct) =>
        await LinuxVm.StartAsync(new LinuxVmOptions { Image = "alpine", Command = [] }, ct);

    /// <summary>The process group id, from /proc/&lt;pid&gt;/stat: "pid (comm) state ppid pgrp ...".</summary>
    static int ProcessGroupOf(int pid)
    {
        string stat = File.ReadAllText($"/proc/{pid}/stat");
        string[] fields = stat[(stat.LastIndexOf(')') + 1)..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return int.Parse(fields[2], CultureInfo.InvariantCulture);
    }
}
