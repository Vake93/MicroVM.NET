namespace MicroVM.VmTests.Shares;

/// <summary>Windows cases (SPEC section 13): long paths, locked files, names Windows doesn't allow.</summary>
[Trait("Category", "Vm")]
[Trait("Host", "Windows")]
public sealed class WindowsShareTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("microvm-winshare-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Timeout(int seconds = 300) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static async Task<LinuxVm> StartAsync(string hostPath, CancellationToken ct)
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file system cases.");
        return await ShareGuest.StartAsync(hostPath, ct);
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
        await vm.ShAsync($"mkdir -p {guestDir} && echo deep > {guestDir}/file.txt", ct);
        string hostFile = Path.Combine(share, segment, segment, segment, "file.txt");
        Log($"host path length: {hostFile.Length}");
        Assert.True(hostFile.Length > 600);
        Assert.Equal("deep\n", await File.ReadAllTextAsync(hostFile, ct));

        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(hostFile) ?? share, "host.txt"),
            "from host\n",
            ct
        );
        Assert.Equal("from host\n", await vm.ShAsync($"cat {guestDir}/host.txt", ct));
        await vm.ShAsync(
            $"mv {guestDir}/host.txt {guestDir}/moved.txt && rm -r /mnt/s/{segment}",
            ct
        );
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
                Log($"locked: {op} -> {r.ExitCode} {r.StandardError.Trim()}");
                Assert.True(
                    r.ExitCode != 0,
                    $"'{op}' succeeded on a file locked with FileShare.None."
                );
            }
            Assert.Contains(
                "locked.txt",
                await vm.ShAsync("ls /mnt/s", ct),
                StringComparison.Ordinal
            );
        }

        Assert.Equal("original\n", await File.ReadAllTextAsync(locked, ct));
        await vm.ShAsync("echo more >> /mnt/s/locked.txt", ct);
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
                $"guest '{name}': exit {r.ExitCode} out [{r.StandardOutput.Replace('\n', '|')}] err [{r.StandardError.Trim()}]"
            );
            Assert.True(
                r.ExitCode == 0 && r.StandardOutput == $"content\n{name}\n",
                $"'{name}' did not round-trip: exit {r.ExitCode}, out [{r.StandardOutput}], err [{r.StandardError}]"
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
        Log(
            $"exit {r.ExitCode} out [{r.StandardOutput.Replace('\n', '|')}] err [{r.StandardError.Trim()}]"
        );
        Assert.Single(Directory.EnumerateFiles(_root));
        Assert.Equal(
            "upper\n",
            await File.ReadAllTextAsync(Directory.EnumerateFiles(_root).Single(), ct)
        );
    }
}
