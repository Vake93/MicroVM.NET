namespace MicroVM.VmTests.Shares;

/// <summary>
/// M7: share cases that only exist on a Linux host. What a guest can reach outside a share through host and guest
/// links (SPEC section 10; results in docs/decisions.md), and case-sensitive names.
/// </summary>
[Trait("Category", "Vm")]
[Trait("Host", "Linux")]
public sealed class LinuxShareTests : IDisposable
{
    const string Secret = "host-secret-outside-the-share";
    readonly string _root = Directory.CreateTempSubdirectory("microvm-linuxshare-").FullName;
    string Share => Path.Combine(_root, "share");
    string Outside => Path.Combine(_root, "outside");
    string SecretFile => Path.Combine(Outside, "secret.txt");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    [Fact]
    public async Task WhatTheGuestCanReachOutsideAShare()
    {
        RequireLinuxVm();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(300));
        await CreateShareWithHostLinksPointingOutAsync(ct);
        await using LinuxVm vm = await StartWithShareAsync(ct);

        // Host symlinks pointing out of the share: the guest resolves them in its own file system, not the host's.
        Assert.DoesNotContain(Secret, await ProbeAsync(vm, "cat /mnt/s/host-abs", ct));
        Assert.DoesNotContain(Secret, await ProbeAsync(vm, "cat /mnt/s/host-rel", ct));
        Assert.DoesNotContain(Secret, await ProbeAsync(vm, "cat /mnt/s/host-dir/secret.txt", ct));

        // A host hard link is the same file as its target: the host user put it in the share, so the guest reads it.
        Assert.Contains(Secret, await ProbeAsync(vm, "cat /mnt/s/host-hard", ct));

        // The guest's own symlinks, "..", and hard links never reach the host's files outside the share.
        Assert.DoesNotContain(
            Secret,
            await ProbeAsync(vm, $"ln -s {SecretFile} /mnt/s/guest-abs && cat /mnt/s/guest-abs", ct)
        );
        Assert.DoesNotContain(
            Secret,
            await ProbeAsync(
                vm,
                "ln -s ../outside/secret.txt /mnt/s/guest-rel && cat /mnt/s/guest-rel",
                ct
            )
        );
        Assert.DoesNotContain(Secret, await ProbeAsync(vm, "cat /mnt/s/../outside/secret.txt", ct));
        Assert.Contains(
            "Cross-device link",
            await ProbeAsync(vm, "ln /etc/hostname /mnt/s/guest-hard", ct)
        );

        // But host programs follow the guest's symlinks, as for any Linux symlink: one the guest points at a host
        // path leads a host program there. Documented in docs/decisions.md.
        Assert.Equal(
            Secret + "\n",
            await File.ReadAllTextAsync(Path.Combine(Share, "guest-abs"), ct)
        );
    }

    [Fact]
    public async Task CaseOnlyDifferencesAreDistinctFiles()
    {
        RequireLinuxVm();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(300));
        Directory.CreateDirectory(Share);
        await using LinuxVm vm = await StartWithShareAsync(ct);

        string listing = await ProbeAsync(
            vm,
            "cd /mnt/s && echo lower > name.txt && echo upper > NAME.txt && ls -1 && cat name.txt",
            ct
        );

        // Linux file systems are case-sensitive: two files, in the guest and on the host.
        Assert.Equal("NAME.txt\nname.txt\nlower\n", listing);
        Assert.Equal("lower\n", await File.ReadAllTextAsync(Path.Combine(Share, "name.txt"), ct));
        Assert.Equal("upper\n", await File.ReadAllTextAsync(Path.Combine(Share, "NAME.txt"), ct));
    }

    /// <summary>
    /// share/ (shared at /mnt/s) beside outside/secret.txt. In the share: symlinks to the secret by absolute and by
    /// relative path, a symlink to the outside folder, and a hard link to the secret.
    /// </summary>
    async Task CreateShareWithHostLinksPointingOutAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Share);
        Directory.CreateDirectory(Outside);
        await File.WriteAllTextAsync(SecretFile, Secret + "\n", ct);
        File.CreateSymbolicLink(Path.Combine(Share, "host-abs"), SecretFile);
        File.CreateSymbolicLink(Path.Combine(Share, "host-rel"), "../outside/secret.txt");
        Directory.CreateSymbolicLink(Path.Combine(Share, "host-dir"), Outside);
        await Tools.RunAsync("ln", ct, SecretFile, Path.Combine(Share, "host-hard")); // .NET has no hard link API
    }

    static void RequireLinuxVm()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux host file system cases.");
    }

    async Task<LinuxVm> StartWithShareAsync(CancellationToken ct) =>
        await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Shares = { new(Share, "/mnt/s") },
            },
            ct
        );

    /// <summary>Runs a script in the guest and returns stdout and stderr together; logs what happened.</summary>
    static async Task<string> ProbeAsync(LinuxVm vm, string script, CancellationToken ct)
    {
        ExecResult r = await vm.ExecAsync(["sh", "-c", script], ct);
        Log($"{script}\n    exit {r.ExitCode}; out [{r.StdOut.Trim()}]; err [{r.StdErr.Trim()}]");
        return r.StdOut + r.StdErr;
    }
}
