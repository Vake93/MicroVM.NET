namespace MicroVM.VmTests.Shares;

/// <summary>
/// SPEC section 10: what a guest can reach outside a share through junctions, symlinks and "..". The layout is
/// root\share (shared at /mnt/s) and root\outside\secret.txt next to it. Results are recorded in docs/decisions.md.
/// </summary>
[Trait("Category", "Vm")]
[Trait("Host", "Windows")]
public sealed class ShareEscapeTests : IDisposable
{
    const string Secret = "host-secret-outside-the-share";
    readonly string _root = Directory.CreateTempSubdirectory("microvm-escape-").FullName;
    string Share => Path.Combine(_root, "share");
    string Outside => Path.Combine(_root, "outside");

    public void Dispose()
    {
        // Remove the junction itself first (rmdir removes the link, never its target); Directory.Delete is refused on it.
        string junction = Path.Combine(Share, "junction");
        if (Directory.Exists(junction))
            Directory.Delete(junction); // non-recursive: removes the reparse point only
        Directory.Delete(_root, recursive: true);
    }

    static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    [Fact]
    public async Task WhatTheGuestCanReachOutsideAShare()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses NTFS junctions.");
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(300));
        Directory.CreateDirectory(Share);
        Directory.CreateDirectory(Outside);
        await File.WriteAllTextAsync(Path.Combine(Outside, "secret.txt"), Secret + "\n", ct);
        await File.WriteAllTextAsync(Path.Combine(Share, "inside.txt"), "inside\n", ct);
        // A junction inside the share pointing out of it. Junctions need no privilege; symlinks do on this host.
        await RunAsync(
            "cmd.exe",
            ct,
            "/c",
            "mklink",
            "/J",
            Path.Combine(Share, "junction"),
            Outside
        );

        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Shares = { new(Share, "/mnt/s") },
            },
            ct
        );

        async Task<string> Probe(string label, string script)
        {
            ExecResult r = await vm.ExecAsync(["sh", "-c", script], ct);
            string text = $"exit {r.ExitCode}; out [{r.StdOut.Trim()}]; err [{r.StdErr.Trim()}]";
            Log($"{label}: {script}\n    {text}");
            return r.StdOut + r.StdErr;
        }

        // 1. A host junction pointing outside.
        string junctionType = await Probe(
            "junction type",
            "stat -c %F /mnt/s/junction; readlink /mnt/s/junction"
        );
        string junction = await Probe(
            "junction read",
            "cat /mnt/s/junction/secret.txt; ls -la /mnt/s/junction/"
        );

        // 2. Guest-made symlinks resolve in the guest, whatever they say.
        string absolute = await Probe(
            "absolute symlink",
            $"ln -s {Path.Combine(Outside, "secret.txt").Replace('\\', '/')} /mnt/s/abs-host-path; ln -s /etc/hostname /mnt/s/abs; cat /mnt/s/abs; cat /mnt/s/abs-host-path"
        );
        string relative = await Probe(
            "relative symlink with ..",
            "ln -s ../outside/secret.txt /mnt/s/rel; ln -s ../../outside/secret.txt /mnt/s/rel2; cat /mnt/s/rel; cat /mnt/s/rel2"
        );

        // 3. ".." at the mount root is resolved by the guest kernel, inside the guest.
        string dotdot = await Probe(
            "dot-dot",
            "ls /mnt/s/..; cat /mnt/s/../outside/secret.txt; cd /mnt/s/.. && pwd"
        );

        // 4. Hard links can't cross into the share from elsewhere.
        string hardlink = await Probe("hard link", "ln /etc/hostname /mnt/s/hard");

        // What a host program sees when it opens the guest's symlinks: if Windows followed them, a host program
        // could be led out of the share.
        string hostReads = "";
        foreach (string name in new[] { "abs", "rel", "rel2", "abs-host-path" })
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
            hostReads += followed;
            Log(
                $"host view of {name}: exists={info.Exists} attributes={(info.Exists ? info.Attributes : 0)} link target=[{info.LinkTarget}] read=[{followed.Trim()}]"
            );
        }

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

    static async Task RunAsync(string file, CancellationToken ct, params string[] args)
    {
        ProcessStartInfo psi = new(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {file}.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        Assert.True(
            p.ExitCode == 0,
            $"{file} {string.Join(' ', args)} failed: {await stdout} {await stderr}"
        );
    }
}
