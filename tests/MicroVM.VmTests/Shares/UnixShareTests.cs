namespace MicroVM.VmTests.Shares;

/// <summary>
/// Linux and macOS host share cases: what a guest can reach outside a share through links (SPEC section 10; results in
/// docs/decisions.md), and names that differ only in case.
/// </summary>
[Trait("Category", "Vm")]
[Trait("Host", "Linux")]
[Trait("Host", "macOS")]
public sealed class UnixShareTests : IDisposable
{
    private const string Secret = "host-secret-outside-the-share";
    private readonly string _root = Directory.CreateTempSubdirectory("microvm-unixshare-").FullName;
    private string Share => Path.Combine(_root, "share");
    private string Outside => Path.Combine(_root, "outside");
    private string SecretFile => Path.Combine(Outside, "secret.txt");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task WhatTheGuestCanReachOutsideAShare()
    {
        RequireUnixVm();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(300));
        await CreateShareWithHostLinksPointingOutAsync(ct);
        await using LinuxVm vm = await ShareGuest.StartAsync(Share, ct);

        // Host symlinks pointing out of the share: the guest resolves them in its own file system, not the host's.
        Assert.DoesNotContain(Secret, await vm.ProbeAsync("cat /mnt/s/host-abs", ct));
        Assert.DoesNotContain(Secret, await vm.ProbeAsync("cat /mnt/s/host-rel", ct));
        Assert.DoesNotContain(Secret, await vm.ProbeAsync("cat /mnt/s/host-dir/secret.txt", ct));

        // A host hard link is the same file as its target: the host user put it in the share, so the guest reads it.
        Assert.Contains(Secret, await vm.ProbeAsync("cat /mnt/s/host-hard", ct));

        // The guest's own symlinks, "..", and hard links never reach the host's files outside the share.
        await vm.SymlinkAsync(SecretFile, "/mnt/s/guest-abs", ct);
        await vm.SymlinkAsync("../outside/secret.txt", "/mnt/s/guest-rel", ct);
        Assert.DoesNotContain(Secret, await vm.ProbeAsync("cat /mnt/s/guest-abs", ct));
        Assert.DoesNotContain(Secret, await vm.ProbeAsync("cat /mnt/s/guest-rel", ct));
        Assert.DoesNotContain(Secret, await vm.ProbeAsync("cat /mnt/s/../outside/secret.txt", ct));
        Assert.Contains(
            "Cross-device link",
            await vm.ProbeAsync("ln /etc/hostname /mnt/s/guest-hard", ct)
        );

        // But host programs follow the guest's symlinks, as for any Linux symlink: one the guest points at a host
        // path leads a host program there. Documented in docs/decisions.md.
        Assert.Equal(
            Secret + "\n",
            await File.ReadAllTextAsync(Path.Combine(Share, "guest-abs"), ct)
        );
    }

    [Fact]
    public async Task CaseOnlyDifferencesFollowTheHostFileSystem()
    {
        RequireUnixVm();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(300));
        Directory.CreateDirectory(Share);
        // Linux file systems are case-sensitive; APFS, macOS's default, isn't (a case-sensitive APFS volume is).
        await File.WriteAllTextAsync(Path.Combine(_root, "probe"), "", ct);
        bool caseSensitive = !File.Exists(Path.Combine(_root, "PROBE"));
        await using LinuxVm vm = await ShareGuest.StartAsync(Share, ct);

        string listing = await vm.ProbeAsync(
            "cd /mnt/s && echo lower > name.txt && echo upper > NAME.txt && ls -1 && cat name.txt",
            ct
        );

        if (caseSensitive)
        {
            // Two files, in the guest and on the host.
            Assert.Equal("NAME.txt\nname.txt\nlower\n", listing);
            Assert.Equal(
                "lower\n",
                await File.ReadAllTextAsync(Path.Combine(Share, "name.txt"), ct)
            );
            Assert.Equal(
                "upper\n",
                await File.ReadAllTextAsync(Path.Combine(Share, "NAME.txt"), ct)
            );
        }
        else
        {
            // One file, keeping the first name, with the second write's content: as on Windows.
            Assert.Equal("name.txt\nupper\n", listing);
            Assert.Equal("name.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(Share))));
        }
    }

    /// <summary>share/ (shared at /mnt/s) beside outside/secret.txt.</summary>
    private async Task CreateShareWithHostLinksPointingOutAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Share);
        Directory.CreateDirectory(Outside);
        await File.WriteAllTextAsync(SecretFile, Secret + "\n", ct);
        File.CreateSymbolicLink(Path.Combine(Share, "host-abs"), SecretFile);
        File.CreateSymbolicLink(Path.Combine(Share, "host-rel"), "../outside/secret.txt");
        Directory.CreateSymbolicLink(Path.Combine(Share, "host-dir"), Outside);
        await Tools.RunAsync("ln", ct, SecretFile, Path.Combine(Share, "host-hard")); // .NET has no hard link API
    }

    private static void RequireUnixVm()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(
            OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Linux and macOS host file system cases."
        );
    }
}
