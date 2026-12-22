using System.Diagnostics;
using System.Text;

namespace MicroVM.VmTests;

/// <summary>M1: boot an image to a shell prompt, from a registry and from a `docker save` file.</summary>
[Trait("Category", "Vm")]
public class BootTests
{
    static async Task BootToShellAndRunAsync(ImageRef image, string expectedOsId)
    {
        var ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        await using var vm = await ShellVm.StartAsync(image, cpus: 1, memoryMb: 512, ct);
        var console = new VmTest.ConsoleWatcher(vm.Instance);
        try
        {
            await console.WaitForAsync("# ", ct);
            await vm.Instance.WriteConsoleAsync(
                "grep ^ID= /etc/os-release; echo M1-$((6*7))\r"u8.ToArray(),
                ct
            );
            await console.WaitForAsync("M1-42", ct);
            Assert.Contains($"ID={expectedOsId}", console.Text, StringComparison.Ordinal);

            // debian:stable-slim has no poweroff; there, DisposeAsync tears the VM down.
            await vm.Instance.WriteConsoleAsync(
                "command -v poweroff >/dev/null && poweroff -f\r"u8.ToArray(),
                ct
            );
            if (expectedOsId == "alpine")
                await vm.Instance.Halted.WaitAsync(TimeSpan.FromSeconds(30), ct);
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
        var ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        if (!await Docker.AvailableAsync(ct))
            Assert.Skip(
                "Docker is not running or can't run Linux images, so there is no `docker save` file to load."
            );

        var file = Path.Combine(Path.GetTempPath(), $"microvm-alpine-{Guid.NewGuid():N}.tar");
        try
        {
            // Pull only when Docker doesn't have it, so a rate-limited Docker Hub doesn't fail the test.
            if (!await Docker.HasImageAsync("alpine", ct))
                await Docker.RunAsync(ct, "pull", "-q", "--platform", "linux/amd64", "alpine");
            await Docker.RunAsync(ct, "save", "-o", file, "alpine");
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
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm",
            "r"
        );
        var before = Directory.Exists(root) ? Directory.GetDirectories(root).ToHashSet() : [];
        var ct = VmTest.Timeout(TimeSpan.FromMinutes(2));
        await using (var vm = await ShellVm.StartAsync("alpine", 1, 512, ct))
        {
            Assert.Single(Directory.GetDirectories(root), d => !before.Contains(d));
        }
        Assert.DoesNotContain(Directory.GetDirectories(root), d => !before.Contains(d));
    }

    [Fact]
    public async Task TooLittleMemoryFailsBeforeBooting()
    {
        VmTest.RequireHypervisor();
        var e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            ShellVm.StartAsync("debian:stable-slim", 1, 64, VmTest.Timeout(TimeSpan.FromMinutes(2)))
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
            var osType = await RunAsync(ct, "info", "--format", "{{.OSType}}");
            return osType.Trim() == "linux";
        }
        catch (Exception e)
            when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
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
        var psi = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"docker {string.Join(' ', args)} failed: {await stderr}"
            );
        return await stdout;
    }
}
