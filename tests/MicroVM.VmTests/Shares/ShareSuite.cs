namespace MicroVM.VmTests.Shares;

/// <summary>
/// The file-share suite every host must pass (SPEC section 13, M4). It uses only portable host APIs, so a later
/// host reuses it by deriving a class with its own fixture. Each test works in its own folder of the shared VM.
/// </summary>
public abstract class ShareSuite(ShareVmFixture fx)
{
    protected ShareVmFixture Fx { get; } = fx;

    static CancellationToken Timeout(int seconds = 300) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    /// <summary>A fresh folder in the read-write share: its host path and its guest path.</summary>
    (string Host, string Guest) Case(string name)
    {
        _ = Fx.Vm; // skips first when there is no VM, before any host path is used
        string host = Path.Combine(Fx.Rw, name);
        if (Directory.Exists(host))
            Directory.Delete(host, recursive: true);
        Directory.CreateDirectory(host);
        return (host, "/mnt/rw/" + name);
    }

    /// <summary>Run a shell script in the guest; it must succeed. Returns stdout.</summary>
    async Task<string> Sh(string script, CancellationToken ct)
    {
        ExecResult r = await Fx.Vm.ExecAsync(["sh", "-c", script], ct);
        Assert.True(
            r.ExitCode == 0,
            $"Guest script failed with {r.ExitCode}:\n{script}\nstdout: {r.StdOut}\nstderr: {r.StdErr}"
        );
        return r.StdOut;
    }

    async Task<ExecResult> Try(string script, CancellationToken ct) =>
        await Fx.Vm.ExecAsync(["sh", "-c", script], ct);

    /// <summary>This process's effective uid and gid on a Linux host, from /proc (.NET has no API for them).</summary>
    static (int Uid, int Gid) HostIds()
    {
        int uid = -1;
        int gid = -1;
        foreach (string line in File.ReadLines("/proc/self/status"))
        {
            // "Uid:\treal\teffective\tsaved\tfs"
            string[] fields = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 2 && fields[0] == "Uid:")
                uid = int.Parse(fields[2], CultureInfo.InvariantCulture);
            else if (fields.Length > 2 && fields[0] == "Gid:")
                gid = int.Parse(fields[2], CultureInfo.InvariantCulture);
        }
        Assert.True(uid >= 0 && gid >= 0, "No Uid or Gid line in /proc/self/status.");
        return (uid, gid);
    }

    [Fact]
    public async Task CreateReadWriteRenameDelete()
    {
        CancellationToken ct = Timeout();
        (string? h, string? g) = Case("crud");

        // Guest creates, host reads.
        await Sh($"echo from-guest > {g}/a.txt && mkdir {g}/sub", ct);
        Assert.Equal("from-guest\n", await File.ReadAllTextAsync(Path.Combine(h, "a.txt"), ct));
        Assert.True(Directory.Exists(Path.Combine(h, "sub")));

        // Host creates, guest reads and appends, host sees the append.
        await File.WriteAllTextAsync(Path.Combine(h, "b.txt"), "from-host\n", ct);
        Assert.Equal("from-host\n", await Sh($"cat {g}/b.txt", ct));
        await Sh($"echo more >> {g}/b.txt", ct);
        Assert.Equal(
            "from-host\nmore\n",
            await File.ReadAllTextAsync(Path.Combine(h, "b.txt"), ct)
        );

        // Overwrite and truncate.
        await Sh($"printf 'xyz' > {g}/b.txt && truncate -s 1 {g}/b.txt", ct);
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(h, "b.txt"), ct));

        // Renames, both ways.
        await Sh($"mv {g}/a.txt {g}/sub/renamed.txt", ct);
        Assert.False(File.Exists(Path.Combine(h, "a.txt")));
        Assert.True(File.Exists(Path.Combine(h, "sub", "renamed.txt")));
        File.Move(Path.Combine(h, "b.txt"), Path.Combine(h, "c.txt"));
        Assert.Equal("gone\n", await Sh($"test -e {g}/b.txt || echo gone", ct));
        Assert.Equal("x", await Sh($"cat {g}/c.txt", ct));
        await Sh($"mv {g}/sub {g}/sub2", ct); // a directory
        Assert.True(File.Exists(Path.Combine(h, "sub2", "renamed.txt")));

        // Deletes, both ways.
        await Sh($"rm {g}/c.txt", ct);
        Assert.False(File.Exists(Path.Combine(h, "c.txt")));
        File.Delete(Path.Combine(h, "sub2", "renamed.txt"));
        Assert.Equal("", await Sh($"ls -A {g}/sub2", ct));
        await Sh($"rmdir {g}/sub2", ct);
        Assert.Empty(Directory.EnumerateFileSystemEntries(h));
    }

    [Fact]
    public async Task Symlinks()
    {
        CancellationToken ct = Timeout();
        (string? h, string? g) = Case("symlinks");
        if (!Fx.KeepsLinuxMetadata)
        {
            // FAT32/exFAT have nowhere to store a link: creating one fails, and leaves nothing behind.
            ExecResult made = await Try(
                $"cd {g} && echo target > file.txt && ln -s file.txt link",
                ct
            );
            Log($"ln -s: exit {made.ExitCode}, stderr: {made.StdErr.Trim()}");
            Assert.NotEqual(0, made.ExitCode);
            Assert.Contains("Operation not permitted", made.StdErr, StringComparison.Ordinal);
            Assert.Equal(
                ["file.txt"],
                Directory.EnumerateFileSystemEntries(h).Select(Path.GetFileName)
            );
            return;
        }
        await Sh(
            $"cd {g} && echo target > file.txt && mkdir dir && echo inner > dir/inner.txt"
                + " && ln -s file.txt link && ln -s dir dirlink && ln -s nowhere dangling",
            ct
        );
        Assert.Equal(
            "file.txt\ndir\nnowhere\n",
            await Sh($"cd {g} && readlink link && readlink dirlink && readlink dangling", ct)
        );
        Assert.Equal("target\ninner\n", await Sh($"cat {g}/link {g}/dirlink/inner.txt", ct));
        Assert.Equal("dangling\n", await Sh($"test -e {g}/dangling || echo dangling", ct));
        Assert.Equal("l\n", await Sh($"stat -c %A {g}/link | cut -c1", ct));

        // The host sees an entry for each link.
        List<string?> names =
        [
            .. Directory.EnumerateFileSystemEntries(h).Select(Path.GetFileName).Order(),
        ];
        Assert.Equal(["dangling", "dir", "dirlink", "file.txt", "link"], names);

        // Removing a link leaves its target.
        await Sh($"rm {g}/link {g}/dirlink", ct);
        Assert.True(File.Exists(Path.Combine(h, "file.txt")));
        Assert.True(File.Exists(Path.Combine(h, "dir", "inner.txt")));
    }

    [Fact]
    public async Task ChmodAndChownAreKept()
    {
        CancellationToken ct = Timeout();
        (string _, string? g) = Case("chmod");
        if (!Fx.KeepsLinuxMetadata)
        {
            // FAT32/exFAT: no modes or owners to keep. chmod and chown report success but change nothing: every
            // file is 777 and owned by root, so clearing the execute bit doesn't stop a script running.
            string probe = await Sh(
                $"cd {g} && touch f && chmod 640 f; echo chmod=$?; stat -c %a f;"
                    + " chown 1000:1000 f; echo chown=$?; stat -c %u:%g f;"
                    + " printf '#!/bin/sh\\necho ran\\n' > s.sh && chmod -x s.sh; ./s.sh",
                ct
            );
            Log(probe);
            Assert.Equal("chmod=0\n777\nchown=0\n0:0\nran\n", probe);
            return;
        }
        Assert.Equal(
            "750\n640\n",
            await Sh(
                $"cd {g} && touch f && chmod 750 f && stat -c %a f && chmod 640 f && stat -c %a f",
                ct
            )
        );
        if (OperatingSystem.IsLinux())
        {
            // Linux host: ownership passes through to the host file (SPEC section 10). Files belong to the host
            // user, and changing the owner needs the host's permission: an unprivileged host can only "chown" a
            // file to itself.
            (int uid, int gid) = HostIds();
            string own = $"{uid}:{gid}";
            Assert.Equal($"{own}\n", await Sh($"cd {g} && stat -c %u:%g f", ct));
            Assert.Equal($"{own}\n", await Sh($"cd {g} && chown {own} f && stat -c %u:%g f", ct));
            int other = uid == 1000 ? 1001 : 1000;
            ExecResult chown = await Try($"cd {g} && chown {other}:{other} f", ct);
            Log(
                $"chown {other}:{other} as host uid {uid}: exit {chown.ExitCode} {chown.StdErr.Trim()}"
            );
            if (uid == 0)
            {
                Assert.Equal(0, chown.ExitCode);
                Assert.Equal($"{other}:{other}\n", await Sh($"cd {g} && stat -c %u:%g f", ct));
            }
            else
            {
                Assert.NotEqual(0, chown.ExitCode);
                Assert.Contains("Operation not permitted", chown.StdErr, StringComparison.Ordinal);
                Assert.Equal($"{own}\n", await Sh($"cd {g} && stat -c %u:%g f", ct));
            }
        }
        else
        {
            // Windows host: guest ownership is stored as metadata, so any uid works.
            Assert.Equal(
                "1000:1000\n",
                await Sh($"cd {g} && chown 1000:1000 f && stat -c %u:%g f", ct)
            );
        }
        // The execute bit works.
        Assert.Equal(
            "ran\n",
            await Sh(
                $"cd {g} && printf '#!/bin/sh\\necho ran\\n' > s.sh && chmod +x s.sh && ./s.sh",
                ct
            )
        );
        // A non-executable file isn't run.
        ExecResult r = await Try($"cd {g} && chmod -x s.sh && ./s.sh", ct);
        Assert.NotEqual(0, r.ExitCode);
    }

    [Fact]
    public async Task LargeFilesKeepTheirContent()
    {
        CancellationToken ct = Timeout(600);
        (string? h, string? g) = Case("large");

        // 1 GiB from the guest.
        string guestHash = await Sh(
            $"dd if=/dev/urandom of={g}/from-guest bs=1M count=1024 2>/dev/null && sha256sum {g}/from-guest | cut -d' ' -f1",
            ct
        );
        string hostFile = Path.Combine(h, "from-guest");
        Assert.Equal(1L << 30, new FileInfo(hostFile).Length);
        Assert.Equal(guestHash.Trim(), await HashAsync(hostFile, ct));

        // 300 MiB from the host.
        string fromHost = Path.Combine(h, "from-host");
        await using (FileStream f = File.Create(fromHost))
        {
            byte[] buf = new byte[1 << 20];
            for (int i = 0; i < 300; i++)
            {
                RandomNumberGenerator.Fill(buf);
                await f.WriteAsync(buf, ct);
            }
        }
        Assert.Equal(
            await HashAsync(fromHost, ct),
            (await Sh($"sha256sum {g}/from-host | cut -d' ' -f1", ct)).Trim()
        );

        // Writes at an offset past 4 GiB (a sparse region before it).
        await Sh(
            $"printf 'tail' | dd of={g}/sparse bs=1 seek=$((5 * 1024 * 1024 * 1024)) 2>/dev/null",
            ct
        );
        string sparse = Path.Combine(h, "sparse");
        Assert.Equal((5L << 30) + 4, new FileInfo(sparse).Length);
        await using (FileStream f = File.OpenRead(sparse))
        {
            f.Seek(5L << 30, SeekOrigin.Begin);
            byte[] tail = new byte[4];
            await f.ReadExactlyAsync(tail, ct);
            Assert.Equal("tail", Encoding.ASCII.GetString(tail));
        }
        Directory.Delete(h, recursive: true);
    }

    [Fact]
    public async Task TenThousandSmallFiles()
    {
        CancellationToken ct = Timeout(600);
        (string? h, string? g) = Case("many");
        const int count = 10_000;

        await Sh(
            $"mkdir {g}/g && cd {g}/g && i=0; while [ $i -lt {count} ]; do echo $i > f$i; i=$((i+1)); done",
            ct
        );
        string[] fromGuest = Directory.GetFiles(Path.Combine(h, "g"));
        Assert.Equal(count, fromGuest.Length);
        Assert.Equal("9999\n", await File.ReadAllTextAsync(Path.Combine(h, "g", "f9999"), ct));

        string hostDir = Directory.CreateDirectory(Path.Combine(h, "h")).FullName;
        for (int i = 0; i < count; i++)
            await File.WriteAllTextAsync(Path.Combine(hostDir, $"f{i}"), $"{i}\n", ct);
        Assert.Equal($"{count}\n", await Sh($"ls {g}/h | wc -l", ct));
        Assert.Equal("1234\n", await Sh($"cat {g}/h/f1234", ct));
        Assert.Equal($"{count}\n", await Sh($"cat {g}/h/* | wc -l", ct));

        await Sh($"rm -r {g}/g {g}/h", ct);
        Assert.Empty(Directory.EnumerateFileSystemEntries(h));
    }

    [Fact]
    public async Task UnicodeNames()
    {
        CancellationToken ct = Timeout();
        (string? h, string? g) = Case("unicode");
        string[] fromGuest =
        [
            "ünïcødé.txt",
            "日本語のファイル.txt",
            "emoji-🙂.txt",
            "Ελληνικά",
            "a b c.txt",
        ];
        await Sh(
            $"cd {g} && for n in {string.Join(' ', fromGuest.Select(n => $"'{n}'"))}; do echo \"$n\" > \"$n\"; done",
            ct
        );
        HashSet<string?> onHost = Directory
            .EnumerateFiles(h)
            .Select(Path.GetFileName)
            .ToHashSet(StringComparer.Ordinal);
        foreach (string n in fromGuest)
        {
            Assert.Contains(n, onHost);
            Assert.Equal(n + "\n", await File.ReadAllTextAsync(Path.Combine(h, n), ct));
        }

        const string fromHost = "café-ñandú-日本.txt";
        await File.WriteAllTextAsync(Path.Combine(h, fromHost), "host\n", ct);
        Assert.Equal(fromHost + "\n", await Sh($"cd {g} && ls -1 | grep '^caf'", ct));
        Assert.Equal("host\n", await Sh($"cat '{g}/{fromHost}'", ct));
    }

    [Fact]
    public async Task ReadOnlyShareCantBeChangedEvenAfterRemountingReadWrite()
    {
        CancellationToken ct = Timeout();
        _ = Fx.Vm;
        const string g = "/mnt/ro";
        Assert.Equal(ShareVmFixture.ReadmeText, await Sh($"cat {g}/readme.txt", ct));

        async Task AssertAllWritesFailAsync(string when)
        {
            foreach (
                string op in new[]
                {
                    $"echo x > {g}/new.txt",
                    $"echo x >> {g}/readme.txt",
                    $"touch {g}/readme.txt",
                    $"chmod 777 {g}/readme.txt",
                    $"mkdir {g}/dir",
                    $"mv {g}/readme.txt {g}/moved.txt",
                    $"rm {g}/readme.txt",
                    $"ln -s readme.txt {g}/link",
                }
            )
            {
                ExecResult r = await Try(op, ct);
                Log($"{when}: {op} -> {r.ExitCode} {r.StdErr.Trim()}");
                Assert.True(r.ExitCode != 0, $"{when}: '{op}' succeeded on a read-only share.");
            }
        }

        await AssertAllWritesFailAsync("mounted ro");
        // Guest root remounts read-write: the guest kernel allows it, but OpenVMM refuses the writes ("ro").
        ExecResult remount = await Try($"mount -o remount,rw {g}; grep ' {g} ' /proc/mounts", ct);
        Log($"remount: {remount.ExitCode} {remount.StdOut.Trim()} {remount.StdErr.Trim()}");
        await AssertAllWritesFailAsync("after remount,rw");

        Assert.Equal(
            ["readme.txt"],
            Directory.EnumerateFileSystemEntries(Fx.Ro).Select(Path.GetFileName)
        );
        Assert.Equal(
            ShareVmFixture.ReadmeText,
            await File.ReadAllTextAsync(Path.Combine(Fx.Ro, "readme.txt"), ct)
        );
    }

    [Fact]
    public async Task MountPointsAreCreatedInsideTheImage()
    {
        CancellationToken ct = Timeout();
        _ = Fx.Vm;
        await File.WriteAllTextAsync(Path.Combine(Fx.Nested, "n.txt"), "nested\n", ct);
        await File.WriteAllTextAsync(Path.Combine(Fx.Linked, "l.txt"), "linked\n", ct);
        Assert.Equal("nested\n", await Sh("cat /srv/deep/nested/share/n.txt", ct));
        // /var/run -> /run in the image: the share is at /run/share-test, not in the agent's own root.
        Assert.Equal(
            "linked\nlinked\n",
            await Sh("cat /var/run/share-test/l.txt /run/share-test/l.txt", ct)
        );
        string mounts = await Sh("grep virtiofs /proc/mounts", ct);
        Log(mounts);
        foreach (
            string p in new[]
            {
                " /mnt/rw ",
                " /mnt/ro ",
                " /srv/deep/nested/share ",
                " /run/share-test ",
            }
        )
            Assert.Contains(p, mounts, StringComparison.Ordinal);
    }

    static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using FileStream f = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
    }
}

/// <summary>The suite on a folder in the temp directory (NTFS on Windows).</summary>
[Trait("Category", "Vm")]
public sealed class LocalShareTests(ShareVmFixture fx)
    : ShareSuite(fx),
        IClassFixture<ShareVmFixture>;
