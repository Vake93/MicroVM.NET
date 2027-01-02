using MicroVM.Debug;
using MicroVM.Images;
using MicroVM.OpenVmm;

namespace MicroVM.VmTests;

[Trait("Category", "Vm")]
public class BootTests
{
    private static async Task BootToShellAndRunAsync(ImageRef image, string expectedOsId)
    {
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        await using ShellVm vm = await ShellVm.StartAsync(new() { Image = image }, ct);
        VmTest.ConsoleWatcher console = new(vm.Instance);
        try
        {
            await console.WaitForAsync("# ", ct);
            await vm.Instance.WriteConsoleAsync(
                "grep ^ID= /etc/os-release; echo ready-$((6*7))\r"u8.ToArray(),
                ct
            );
            await console.WaitForAsync("ready-42", ct);
            Assert.Contains($"ID={expectedOsId}", console.Text, StringComparison.Ordinal);

            // Ctrl+C reaches the foreground job: without it, the echo waits for the sleep.
            await vm.Instance.WriteConsoleAsync(
                "sh -c 'echo job-$((1+1)); exec sleep 60'\r"u8.ToArray(),
                ct
            );
            await console.WaitForAsync("job-2", ct);
            await vm.Instance.WriteConsoleAsync("\u0003echo C-$((1+1))\r"u8.ToArray(), ct);
            using (
                CancellationTokenSource soon = CancellationTokenSource.CreateLinkedTokenSource(ct)
            )
            {
                soon.CancelAfter(TimeSpan.FromSeconds(10));
                await console.WaitForAsync("C-2", soon.Token);
            }

            // Leaving the shell powers the VM off; the shell must not be PID 1, or the kernel panics.
            await vm.Instance.WriteConsoleAsync("exit\r"u8.ToArray(), ct);
            await vm.Instance.Halted.WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.DoesNotContain("Kernel panic", console.Text, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException)
        {
            throw new Xunit.Sdk.XunitException(
                $"{e.Message}\n--- console ---\n{vm.Instance.ReadConsoleTail()}\n--- openvmm ---\n{vm.Instance.ReadVmmLog()}"
            );
        }
    }

    [Fact]
    public async Task BootsAlpineFromRegistryToShell()
    {
        VmTest.RequireHypervisor();
        await BootToShellAndRunAsync("alpine", "alpine");
    }

    [Fact]
    public async Task BootsAlpineFromDockerSaveFileToShell()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        if (!await Docker.AvailableAsync(ct))
            Assert.Skip(
                "Docker is not running or can't run Linux images, so there is no `docker save` file to load."
            );

        string file = Path.Combine(Path.GetTempPath(), $"microvm-alpine-{Guid.NewGuid():N}.tar");
        try
        {
            // Pull only when Docker doesn't have it, so a rate-limited Docker Hub doesn't fail the test.
            if (!await Docker.HasImageAsync("alpine", ct))
                await Docker.RunAsync(
                    ct,
                    "pull",
                    "-q",
                    "--platform",
                    $"linux/{OciPlatform.Current.Architecture}",
                    "alpine"
                );
            // The full tag: `docker save alpine` saves every alpine tag, and other tests pull alpine:3.22, which can
            // be the same image. The library refuses archives with more than one image.
            await Docker.RunAsync(ct, "save", "-o", file, "alpine:latest");
            await BootToShellAndRunAsync(ImageRef.FromArchive(file), "alpine");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task PrivateDirectoryIsRemovedAfterDispose()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(2));
        string folder;
        await using (ShellVm vm = await ShellVm.StartAsync(new() { Image = "alpine" }, ct))
        {
            folder = Assert.IsType<OpenVmmInstance>(vm.Instance).RunFolder;
            // So that the leak checks of other tests look in the right place.
            Assert.Contains(folder, RunFolders.Snapshot());
            Assert.True(RunFolders.InUse(folder));
        }
        Assert.False(Directory.Exists(folder)); // only ours: other programs may start VMs at the same time
    }

    [Fact]
    public async Task TooLittleMemoryForAnInitramfsFailsBeforeBooting()
    {
        VmTest.RequireHypervisor();
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            ShellVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "debian:stable-slim",
                    MemoryMb = 128,
                }.WithInitramfsImage(),
                VmTest.Timeout(TimeSpan.FromMinutes(2))
            )
        );
        Assert.Contains("needs at least", e.Message, StringComparison.Ordinal);
    }
}
