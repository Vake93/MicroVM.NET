namespace MicroVM.VmTests.Shares;

/// <summary>M4's Windows cases (SPEC section 13): long paths, locked files, names Windows doesn't allow.</summary>
[Trait("Category", "Vm")]
public sealed class WindowsShareTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("microvm-winshare-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    static CancellationToken Timeout(int seconds = 300) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    static async Task<LinuxVm> StartAsync(string hostPath, CancellationToken ct)
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file system cases.");
        return await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Shares = { new(hostPath, "/mnt/s") },
            },
            ct
        );
    }

    static async Task<string> Sh(LinuxVm vm, string script, CancellationToken ct)
    {
        ExecResult r = await vm.ExecAsync(["sh", "-c", script], ct);
        Assert.True(
            r.ExitCode == 0,
            $"Guest script failed with {r.ExitCode}:\n{script}\nstdout: {r.StdOut}\nstderr: {r.StdErr}"
        );
        return r.StdOut;
    }

    [Fact]
    public async Task PathsOver260Characters()
    {
        CancellationToken ct = Timeout();
        // The share root itself is past MAX_PATH...
        string share = _root;
        while (share.Length < 280)
            share = Path.Combine(share, new string('r', 50));
        Directory.CreateDirectory(share);
        await using LinuxVm vm = await StartAsync(share, ct);

        // ...and the guest makes the host paths longer still.
        string segment = new('g', 100);
        string guestDir = $"/mnt/s/{segment}/{segment}/{segment}";
        await Sh(vm, $"mkdir -p {guestDir} && echo deep > {guestDir}/file.txt", ct);
        string hostFile = Path.Combine(share, segment, segment, segment, "file.txt");
        Log($"host path length: {hostFile.Length}");
        Assert.True(hostFile.Length > 600);
        Assert.Equal("deep\n", await File.ReadAllTextAsync(hostFile, ct));

        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(hostFile) ?? share, "host.txt"),
            "from host\n",
            ct
        );
        Assert.Equal("from host\n", await Sh(vm, $"cat {guestDir}/host.txt", ct));
        await Sh(vm, $"mv {guestDir}/host.txt {guestDir}/moved.txt && rm -r /mnt/s/{segment}", ct);
        Assert.Empty(Directory.EnumerateFileSystemEntries(share));
    }

    [Fact]
    public async Task FilesLockedByAnotherProcessFailCleanly()
    {
        CancellationToken ct = Timeout();
        string locked = Path.Combine(_root, "locked.txt");
        await File.WriteAllTextAsync(locked, "original\n", ct);
        await using LinuxVm vm = await StartAsync(_root, ct);

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            foreach (
                string op in new[]
                {
                    "cat /mnt/s/locked.txt",
                    "echo more >> /mnt/s/locked.txt",
                    "echo new > /mnt/s/locked.txt",
                    "rm /mnt/s/locked.txt",
                    "mv /mnt/s/locked.txt /mnt/s/renamed.txt",
                }
            )
            {
                // Must fail promptly with an error, not hang the guest.
                using CancellationTokenSource quick =
                    CancellationTokenSource.CreateLinkedTokenSource(ct);
                quick.CancelAfter(TimeSpan.FromSeconds(15));
                ExecResult r = await vm.ExecAsync(["sh", "-c", op], quick.Token);
                Log($"locked: {op} -> {r.ExitCode} {r.StdErr.Trim()}");
                Assert.True(
                    r.ExitCode != 0,
                    $"'{op}' succeeded on a file locked with FileShare.None."
                );
            }
            // Listing and stat still work.
            Assert.Contains("locked.txt", await Sh(vm, "ls /mnt/s", ct), StringComparison.Ordinal);
        }

        Assert.Equal("original\n", await File.ReadAllTextAsync(locked, ct));
        // Once the lock is gone, the guest can use the file again.
        await Sh(vm, "echo more >> /mnt/s/locked.txt", ct);
        Assert.Equal("original\nmore\n", await File.ReadAllTextAsync(locked, ct));
    }

    [Fact]
    public async Task NamesInvalidOnWindowsRoundTripInTheGuest()
    {
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartAsync(_root, ct);
        // Characters Windows reserves, reserved device names, and trailing dots and spaces.
        string[] names =
        [
            "colon:name",
            "question?",
            "star*",
            "less<more>",
            "pipe|",
            "quote\"",
            "back\\slash",
            "trailing.",
            "trailing ",
            "CON",
            "aux.txt",
            "nul",
            "COM1",
        ];
        foreach (string name in names)
        {
            string quoted = "'" + name.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            ExecResult r = await vm.ExecAsync(
                [
                    "sh",
                    "-c",
                    $"cd /mnt/s && echo content > {quoted} && cat {quoted} && ls -1 | grep -Fx -- {quoted}",
                ],
                ct
            );
            Log(
                $"guest '{name}': exit {r.ExitCode} out [{r.StdOut.Replace('\n', '|')}] err [{r.StdErr.Trim()}]"
            );
            Assert.True(
                r.ExitCode == 0 && r.StdOut == $"content\n{name}\n",
                $"'{name}' did not round-trip: exit {r.ExitCode}, out [{r.StdOut}], err [{r.StdErr}]"
            );
        }
        foreach (
            string? hostName in Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName)
        )
            Log(
                $"host sees: '{hostName}' ({string.Join(' ', (hostName ?? "").Select(c => ((int)c).ToString("X4", CultureInfo.InvariantCulture)))})"
            );
        Assert.Equal(names.Length, Directory.EnumerateFileSystemEntries(_root).Count());
    }

    [Fact]
    public async Task CaseOnlyDifferencesCollide()
    {
        // NTFS is case-insensitive by default (SPEC section 10 says to document this). Record what the guest sees.
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartAsync(_root, ct);
        ExecResult r = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "cd /mnt/s && echo lower > name.txt && echo upper > NAME.txt; ls -1; cat name.txt",
            ],
            ct
        );
        Log($"exit {r.ExitCode} out [{r.StdOut.Replace('\n', '|')}] err [{r.StdErr.Trim()}]");
        Assert.Single(Directory.EnumerateFiles(_root));
        Assert.Equal(
            "upper\n",
            await File.ReadAllTextAsync(Directory.EnumerateFiles(_root).Single(), ct)
        );
    }
}

/// <summary>
/// The shared suite on a non-NTFS volume (M4: "a non-NTFS volume"). Set MICROVM_TEST_NONNTFS_DIR to an empty-able
/// folder on a FAT32 or exFAT volume. Without it these tests skip, and a skip is not a pass.
/// </summary>
public sealed class NonNtfsShareVmFixture : ShareVmFixture
{
    public const string Variable = "MICROVM_TEST_NONNTFS_DIR";

    public override bool KeepsLinuxMetadata => false;

    protected override string? CreateRoot()
    {
        string? dir = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(dir))
        {
            SkipReason = $"Set {Variable} to a folder on a FAT32 or exFAT volume to run these.";
            return null;
        }
        string root = Path.GetPathRoot(Path.GetFullPath(dir)) ?? dir;
        string format = new DriveInfo(root).DriveFormat;
        if (string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{Variable} is on an NTFS volume ({root}); it must be another file system."
            );
        return Directory
            .CreateDirectory(
                Path.Combine(dir, "microvm-shares-" + Guid.NewGuid().ToString("N")[..8])
            )
            .FullName;
    }
}

[Trait("Category", "Vm")]
public sealed class NonNtfsShareTests(NonNtfsShareVmFixture fx)
    : ShareSuite(fx),
        IClassFixture<NonNtfsShareVmFixture>;
