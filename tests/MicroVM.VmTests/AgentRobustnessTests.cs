using System.Formats.Tar;
using MicroVM.Agent;

namespace MicroVM.VmTests;

/// <summary>What the agent, PID 1, must survive: a guest out of threads, odd images, and calls closed at a bad moment.</summary>
[Trait("Category", "Vm")]
public class AgentRobustnessTests
{
    private static CancellationToken Timeout(int seconds = 120) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    private static async Task<LinuxVm> StartAlpineAsync(ImageRef image, CancellationToken ct)
    {
        VmTest.RequireHypervisor();
        return await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = image, StartMainProcess = false },
            ct
        );
    }

    /// <summary>An unhandled failure to create a thread ends PID 1, and with it the VM.</summary>
    [Fact]
    public async Task AnExecWhileTheGuestIsOutOfThreadsFailsAndTheVmKeepsRunning()
    {
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartAlpineAsync("alpine", ct);
        // Only builtins: once the limit is this low, the shell can't start a process either. The read that times out
        // is a sleep: .NET ends idle pool threads after 20 s, unless told not to, and then needs new ones.
        await using IVmProcess shell = await vm.StartProcessAsync(
            [
                "sh",
                "-c",
                "f=/proc/sys/kernel/threads-max; max=$(cat $f); echo 20 > $f; read -t 25 x; echo low; read x; echo $max > $f; echo restored; read x",
            ],
            ct
        );
        using StreamReader output = new(shell.StandardOutput);
        Assert.Equal("low", await output.ReadLineAsync(ct));

        // The first ones may get the helpers that wait for a command.
        LinuxVmException? failure = null;
        for (int i = 0; i < 5 && failure is null; i++)
            try
            {
                Assert.Equal(0, (await vm.ExecAsync(["true"], ct)).ExitCode);
            }
            catch (LinuxVmException e)
            {
                failure = e;
            }
        TestContext.Current.TestOutputHelper?.WriteLine($"The exec: {failure}");
        Assert.NotNull(failure);
        LinuxVmException read = await Assert.ThrowsAsync<LinuxVmException>(() =>
            vm.ReadFileAsync("/etc/passwd", ct)
        );
        Assert.StartsWith("Could not read /etc/passwd", read.Message, StringComparison.Ordinal);
        Assert.Equal(VmState.Running, vm.State);

        await shell.StandardInput.WriteAsync("\n"u8.ToArray(), ct);
        Assert.Equal("restored", await output.ReadLineAsync(ct));
        Assert.Equal(new ExecResult(0, "ok\n", ""), await vm.ExecAsync(["echo", "ok"], ct));
    }

    /// <summary>The link is absolute, so it must resolve inside the image, not in the agent's own root.</summary>
    [Fact]
    public async Task AnImageWhoseEtcIsASymlinkBoots()
    {
        CancellationToken ct = Timeout();
        using TestArchive image = await TestArchive.CreateAsync(
            (layer, _) =>
                WriteLayerAsync(
                    layer,
                    new PaxTarEntry(TarEntryType.Directory, "real/"),
                    new PaxTarEntry(TarEntryType.Directory, "real/etc/"),
                    new PaxTarEntry(TarEntryType.SymbolicLink, "etc") { LinkName = "/real/etc" }
                ),
            ct
        );
        await using LinuxVm vm = await StartAlpineAsync(ImageRef.FromArchive(image.FilePath), ct);
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", "readlink /etc; ls /real/etc; grep -c localhost /real/etc/hosts"],
            ct
        );
        Assert.Equal(new ExecResult(0, "/real/etc\nhostname\nhosts\nresolv.conf\n2\n", ""), r);
    }

    [Fact]
    public async Task AnImagesSymlinksInEtcAreReplacedNotFollowed()
    {
        CancellationToken ct = Timeout();
        using TestArchive image = await TestArchive.CreateAsync(
            (layer, _) =>
                WriteLayerAsync(
                    layer,
                    new PaxTarEntry(TarEntryType.SymbolicLink, "etc/hosts.microvm-tmp")
                    {
                        LinkName = "/marker",
                    },
                    new PaxTarEntry(TarEntryType.SymbolicLink, "etc/resolv.conf")
                    {
                        LinkName = "/marker",
                    }
                ),
            ct
        );
        await using LinuxVm vm = await StartAlpineAsync(ImageRef.FromArchive(image.FilePath), ct);
        // /proc/1/root is the agent's own root.
        ExecResult r = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "ls -d /marker /proc/1/root/marker /etc/*microvm-tmp 2>/dev/null; [ ! -L /etc/resolv.conf ] && grep -c localhost /etc/hosts",
            ],
            ct
        );
        Assert.Equal(new ExecResult(0, "2\n", ""), r);
    }

    /// <summary>
    /// The agent waits 2 s for a child that holds the output open; the call is closed within that time. The console
    /// tail is what explains a crash, so an ordinary cancel must not fill it.
    /// </summary>
    [Fact]
    public async Task ACallClosedWhileItsChildrenHoldTheOutputKillsThemAndIsNotReportedAsAnError()
    {
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartAlpineAsync("alpine", ct);
        IVmProcess p = await vm.StartProcessAsync(["sh", "-c", "sleep 7006 & echo up"], ct);
        Assert.Equal(3, await p.StandardOutput.ReadAtLeastAsync(new byte[3], 3, true, ct));
        await vm.AssertNoProcessAsync("sh -c sleep 7006");
        await p.DisposeAsync();
        await vm.AssertNoProcessAsync("sleep 7006");

        // The console can be read only once the VM has failed.
        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["sh", "-c", "echo c > /proc/sysrq-trigger; sleep 30"], ct)
        );
        Assert.Contains("Kernel panic", e.ConsoleTail, StringComparison.Ordinal);
        Assert.DoesNotContain("microvm-agent", e.ConsoleTail, StringComparison.Ordinal);
    }

    /// <summary>The host only sees such a call end, so the console tail is the one place to learn why.</summary>
    [Fact]
    public async Task AFrameThatDoesNotBelongInACallIsReportedOnTheConsole()
    {
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartAlpineAsync("alpine", ct);
        await using (FrameStream call = await vm.ConnectAgentAsync(ct))
        {
            ExecStart cat = ExecRequests.ForExec(null, new() { Image = "alpine" }, ["cat"]);
            await call.WriteAsync(cat.Encode(), ct);
            Assert.Equal(FrameType.Started, (await call.ReadAsync(ct))?.Type);
            await call.WriteAsync(Frames.Empty(FrameType.Closed), ct); // only the agent sends that
            await vm.AssertNoProcessAsync("cat");
        }

        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            vm.ExecAsync(["sh", "-c", "echo c > /proc/sysrq-trigger; sleep 30"], ct)
        );
        Assert.Contains("microvm-agent: ending a call: ", e.ConsoleTail, StringComparison.Ordinal);
    }

    /// <summary>As systemd sets them: a link another user left in /tmp doesn't redirect root.</summary>
    [Fact]
    public async Task LinksInStickyFoldersAreProtected()
    {
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartAlpineAsync("alpine", ct);
        ExecResult planted = await vm.ExecAsync(
            ["ln", "-s", "/root/new", "/tmp/link"],
            new ExecOptions { User = "nobody" },
            ct
        );
        Assert.Equal(0, planted.ExitCode);
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", "echo x > /tmp/link; ls /root/new; cat /proc/sys/fs/protected_hardlinks"],
            ct
        );
        Assert.Equal("1\n", r.StandardOutput);
    }

    /// <summary>In a busy guest the agent is slow to accept connections, so they have to wait for it.</summary>
    [Fact]
    public async Task ManyConnectionsAtOnceAreAllAccepted()
    {
        CancellationToken ct = Timeout();
        VmTest.RequireHypervisor();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Cpus = 1,
            },
            ct
        );
        await using (
            await vm.StartProcessAsync(["nice", "-n", "-20", "sh", "-c", "while :; do :; done"], ct)
        )
        {
            FrameStream[] connections = await Task.WhenAll(
                Enumerable.Range(0, 500).Select(_ => vm.ConnectAgentAsync(ct))
            );
            foreach (FrameStream connection in connections)
                await connection.DisposeAsync();
        }
        Assert.Equal(new ExecResult(0, "ok\n", ""), await vm.ExecAsync(["echo", "ok"], ct));
    }

    private static async Task WriteLayerAsync(string path, params PaxTarEntry[] entries)
    {
        await using FileStream f = File.Create(path);
        await using TarWriter tar = new(f, TarEntryFormat.Pax);
        foreach (PaxTarEntry entry in entries)
        {
            if (entry.EntryType == TarEntryType.Directory)
                entry.Mode = (UnixFileMode)0x1ED; // 0755
            await tar.WriteEntryAsync(entry);
        }
    }
}
