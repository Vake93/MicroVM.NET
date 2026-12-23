using System.ComponentModel;
using MicroVM.Images;

namespace MicroVM.VmTests;

[Trait("Category", "Vm")]
public class BootTests
{
    static async Task BootToShellAndRunAsync(ImageRef image, string expectedOsId)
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
            await vm.Instance.WriteConsoleAsync("sleep 60\r"u8.ToArray(), ct);
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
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
    public async Task BootsDebianFromRegistryToShell()
    {
        VmTest.RequireHypervisor();
        await BootToShellAndRunAsync("debian:stable-slim", "debian");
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
                    $"linux/{HostPlatform.Current.Architecture}",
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
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm",
            "r"
        );
        HashSet<string> before = Directory.Exists(root) ? [.. Directory.GetDirectories(root)] : [];
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(2));
        await using (ShellVm vm = await ShellVm.StartAsync(new() { Image = "alpine" }, ct))
        {
            Assert.Single(Directory.GetDirectories(root), d => !before.Contains(d));
        }
        Assert.DoesNotContain(Directory.GetDirectories(root), d => !before.Contains(d));
    }

    [Fact]
    public async Task TooLittleMemoryForAnInitramfsFailsBeforeBooting()
    {
        VmTest.RequireHypervisor();
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            ShellVm.StartAsync(
                new()
                {
                    Image = "debian:stable-slim",
                    MemoryMb = 128,
                    Rootfs = RootfsFormat.Initramfs,
                },
                VmTest.Timeout(TimeSpan.FromMinutes(2))
            )
        );
        Assert.Contains("needs at least", e.Message, StringComparison.Ordinal);
    }
}

internal static class Docker
{
    /// <summary>Docker is running and can pull Linux images (hosted Windows runners have Windows containers only).</summary>
    public static async Task<bool> AvailableAsync(CancellationToken ct)
    {
        try
        {
            string osType = await RunAsync(ct, "info", "--format", "{{.OSType}}");
            return osType.Trim() == "linux";
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public static async Task<bool> HasImageAsync(string image, CancellationToken ct)
    {
        try
        {
            await RunAsync(ct, "image", "inspect", "--format", "{{.Architecture}}", image);
            return true;
        }
        catch (InvalidOperationException e)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Image {image} not in Docker: {e.Message}"
            );
            return false;
        }
    }

    public static async Task<string> RunAsync(CancellationToken ct, params string[] args)
    {
        ProcessStartInfo psi = new("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"docker {string.Join(' ', args)} failed: {await stderr}"
            );
        return await stdout;
    }
}
