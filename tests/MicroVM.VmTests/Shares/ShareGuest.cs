namespace MicroVM.VmTests.Shares;

/// <summary>Starting a VM with a share and running shell scripts in it, for the share tests.</summary>
internal static class ShareGuest
{
    /// <summary>An alpine VM with <paramref name="hostPath"/> shared at /mnt/s.</summary>
    public static async Task<LinuxVm> StartAsync(string hostPath, CancellationToken ct) =>
        await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Shares = { new(hostPath, "/mnt/s") },
            },
            ct
        );

    /// <summary>Run a shell script in the guest; it must succeed. Returns stdout.</summary>
    public static async Task<string> ShAsync(this LinuxVm vm, string script, CancellationToken ct)
    {
        ExecResult r = await vm.ExecAsync(["sh", "-c", script], ct);
        Assert.True(
            r.ExitCode == 0,
            $"Guest script failed with {r.ExitCode}:\n{script}\nstdout: {r.StandardOutput}\nstderr: {r.StandardError}"
        );
        return r.StandardOutput;
    }

    /// <summary>Makes a symlink in the guest and checks that it's there, so a test can't pass because it's missing.</summary>
    public static async Task SymlinkAsync(
        this LinuxVm vm,
        string target,
        string link,
        CancellationToken ct
    ) =>
        Assert.Equal(
            target + "\n",
            await vm.ShAsync($"ln -s '{target}' '{link}' && readlink '{link}'", ct)
        );

    /// <summary>Runs a script that may fail and returns stdout and stderr together; logs what happened.</summary>
    public static async Task<string> ProbeAsync(
        this LinuxVm vm,
        string script,
        CancellationToken ct,
        string? label = null
    )
    {
        ExecResult r = await vm.ExecAsync(["sh", "-c", script], ct);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{(label is null ? "" : label + ": ")}{script}\n    exit {r.ExitCode}; out [{r.StandardOutput.Trim()}]; err [{r.StandardError.Trim()}]"
        );
        return r.StandardOutput + r.StandardError;
    }
}
