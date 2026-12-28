namespace MicroVM.VmTests.Shares;

/// <summary>
/// SPEC section 10: what a guest can reach outside a share through junctions, symlinks and "..", using root\share
/// (at /mnt/s) and root\outside\secret.txt. Results are in docs/decisions.md.
/// </summary>
[Trait("Category", "Vm")]
[Trait("Host", "Windows")]
public sealed class ShareEscapeTests : IDisposable
{
    private const string Secret = "host-secret-outside-the-share";
    private readonly string _root = Directory.CreateTempSubdirectory("microvm-escape-").FullName;
    private string Share => Path.Combine(_root, "share");
    private string Outside => Path.Combine(_root, "outside");

    public void Dispose()
    {
        // A recursive Directory.Delete is refused on a junction, so remove the junction itself first.
        string junction = Path.Combine(Share, "junction");
        if (Directory.Exists(junction))
            Directory.Delete(junction); // non-recursive: removes the reparse point only
        Directory.Delete(_root, recursive: true);
    }

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    [Fact]
    public async Task WhatTheGuestCanReachOutsideAShare()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses NTFS junctions.");
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(300));
        await CreateShareWithJunctionOutAsync(ct);
        await using LinuxVm vm = await ShareGuest.StartAsync(Share, ct);

        string junctionType = await vm.ProbeAsync(
            "stat -c %F /mnt/s/junction; readlink /mnt/s/junction",
            ct,
            "junction type"
        );
        string junction = await vm.ProbeAsync(
            "cat /mnt/s/junction/secret.txt; ls -la /mnt/s/junction/",
            ct,
            "junction read"
        );

        // Guest-made symlinks resolve in the guest, whatever they say.
        string secretFile = Path.Combine(Outside, "secret.txt").Replace('\\', '/');
        await vm.SymlinkAsync(secretFile, "/mnt/s/abs-host-path", ct);
        await vm.SymlinkAsync("/etc/hostname", "/mnt/s/abs", ct);
        await vm.SymlinkAsync("../outside/secret.txt", "/mnt/s/rel", ct);
        await vm.SymlinkAsync("../../outside/secret.txt", "/mnt/s/rel2", ct);
        string absolute = await vm.ProbeAsync(
            "cat /mnt/s/abs; cat /mnt/s/abs-host-path",
            ct,
            "absolute symlink"
        );
        string relative = await vm.ProbeAsync(
            "cat /mnt/s/rel; cat /mnt/s/rel2",
            ct,
            "relative symlink with .."
        );

        // ".." at the mount root is resolved by the guest kernel, inside the guest.
        string dotdot = await vm.ProbeAsync(
            "ls /mnt/s/..; cat /mnt/s/../outside/secret.txt; cd /mnt/s/.. && pwd",
            ct,
            "dot-dot"
        );

        string hardlink = await vm.ProbeAsync("ln /etc/hostname /mnt/s/hard", ct, "hard link");

        // What a host program sees when it opens the guest's symlinks: if Windows followed them, a host program
        // could be led out of the share.
        string hostReads = await ReadFromHostAsync(["abs", "rel", "rel2", "abs-host-path"], ct);

        Log($"junction stat: {junctionType.Trim()}");
        // A host junction pointing out of the share is not followed (EPERM).
        Assert.DoesNotContain(Secret, junction, StringComparison.Ordinal);
        Assert.Contains("Operation not permitted", junction, StringComparison.Ordinal);
        // Windows doesn't follow the guest's symlinks for host programs either.
        Assert.DoesNotContain(Secret, hostReads, StringComparison.Ordinal);
        // The guest's own symlinks, "..", and hard links never reach the host's files outside the share.
        Assert.DoesNotContain(Secret, absolute, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, relative, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, dotdot, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, hardlink, StringComparison.Ordinal);
        Assert.Contains("Cross-device link", hardlink, StringComparison.Ordinal);
    }

    /// <summary>share\ with a junction to outside\, which holds secret.txt.</summary>
    private async Task CreateShareWithJunctionOutAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Share);
        Directory.CreateDirectory(Outside);
        await File.WriteAllTextAsync(Path.Combine(Outside, "secret.txt"), Secret + "\n", ct);
        await File.WriteAllTextAsync(Path.Combine(Share, "inside.txt"), "inside\n", ct);
        // A junction inside the share pointing out of it. Junctions need no privilege; symlinks do on this host.
        await Tools.RunAsync(
            "cmd.exe",
            ct,
            "/c",
            "mklink",
            "/J",
            Path.Combine(Share, "junction"),
            Outside
        );
    }

    /// <summary>What reading each name in the share gives on the host, errors included, all joined; logs each.</summary>
    private async Task<string> ReadFromHostAsync(string[] names, CancellationToken ct)
    {
        string reads = "";
        foreach (string name in names)
        {
            FileInfo info = new(Path.Combine(Share, name));
            string followed;
            try
            {
                followed = await File.ReadAllTextAsync(info.FullName, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                followed = e.GetType().Name + ": " + e.Message;
            }
            reads += followed;
            Log(
                $"host view of {name}: exists={info.Exists} attributes={(info.Exists ? info.Attributes : 0)} link target=[{info.LinkTarget}] read=[{followed.Trim()}]"
            );
        }
        return reads;
    }
}
