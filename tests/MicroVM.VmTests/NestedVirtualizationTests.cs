using System.Runtime.InteropServices;

namespace MicroVM.VmTests;

/// <summary>LinuxVmOptions.NestedVirtualization: /dev/kvm in the guest, or a clear refusal.</summary>
[Trait("Category", "Vm")]
public class NestedVirtualizationTests
{
    private static CancellationToken Timeout(int seconds = 300) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static void RequireNested()
    {
        VmTest.RequireHypervisor();
        if (!LinuxVm.GetCapabilities().NestedVirtualization)
            Assert.Skip("This host can't give guests hardware virtualization.");
    }

    // KVM_GET_API_VERSION and KVM_CREATE_VM: _IO(0xAE, 0x00) and _IO(0xAE, 0x01).
    private const string CreateVm = """
        import fcntl, os
        fd = os.open("/dev/kvm", os.O_RDWR)
        print("api", fcntl.ioctl(fd, 0xAE00))
        print("vm", fcntl.ioctl(fd, 0xAE01, 0) >= 0)
        """;

    [Fact]
    public async Task OnGivesTheGuestAWorkingKvmThatAnyUserCanOpen()
    {
        RequireNested();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "python:3-alpine",
                StartMainProcess = false,
                MemoryMb = 1024,
                NestedVirtualization = true,
            },
            ct
        );

        ExecResult r = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "stat -c %a /dev/kvm; grep -cwE 'vmx|svm' /proc/cpuinfo; dmesg | grep -c blacklisted || true",
            ],
            ct
        );
        Log(r.StandardOutput + r.StandardError);
        string[] lines = r.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("666", lines[0]);
        Assert.NotEqual("0", lines[1]); // the CPU flag
        Assert.Equal("0", lines[2]); // the host didn't skip KVM's start-up

        ExecResult kvm = await vm.ExecAsync(
            ["python3", "-c", CreateVm],
            new ExecOptions { User = "nobody" },
            ct
        );
        Log(kvm.StandardOutput + kvm.StandardError);
        Assert.Equal(0, kvm.ExitCode);
        Assert.Contains("api 12", kvm.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("vm True", kvm.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnHasTapDevicesAndNatForInnerVms()
    {
        RequireNested();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                MemoryMb = 1024,
                NestedVirtualization = true,
            },
            ct
        );

        ExecResult r = await vm.ExecAsync(
            [
                "sh",
                "-c",
                """
                set -e
                apk add -q nftables iptables iproute2 >/dev/null
                test -c /dev/net/tun && test -c /dev/vhost-net && test -c /dev/vhost-vsock
                ip tuntap add tap0 mode tap && ip link set tap0 up
                nft add table ip t
                nft add chain ip t post '{ type nat hook postrouting priority 100; }'
                nft add rule ip t post oifname eth0 masquerade
                iptables -t nat -A POSTROUTING -s 10.200.0.0/24 -j MASQUERADE
                iptables -V
                echo done
                """.ReplaceLineEndings("\n"), // a Windows checkout has CRLF
            ],
            ct
        );
        Log(r.StandardOutput + r.StandardError);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("done", r.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OffHasNoKvmAndACleanKernelLog()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(120);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", StartMainProcess = false },
            ct
        );

        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", "test -e /dev/kvm && echo kvm; grep -cwE 'vmx|svm' /proc/cpuinfo; dmesg"],
            ct
        );
        string[] lines = r.StandardOutput.Split('\n');
        Assert.Equal("0", lines[0]); // no /dev/kvm (that would print "kvm" first), no CPU flag
        Assert.DoesNotContain("VMX not supported", r.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("SVM not supported", r.StandardOutput, StringComparison.Ordinal);
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            // The names in initcall_blacklist still exist in the kernel: otherwise the flag does nothing.
            Assert.Contains(
                "initcall svm_init blacklisted",
                r.StandardOutput,
                StringComparison.Ordinal
            );
            Assert.Contains(
                "initcall vt_init blacklisted",
                r.StandardOutput,
                StringComparison.Ordinal
            );
        }
    }

    [Fact]
    public async Task OnIsRefusedBeforeAnyDownloadWhereTheHostCantDoIt()
    {
        VmTest.RequireHypervisor();
        if (LinuxVm.GetCapabilities().NestedVirtualization)
            Assert.Skip("This host supports nested virtualization.");
        CancellationToken ct = Timeout(60);
        HostNotSupportedException e = await Assert.ThrowsAsync<HostNotSupportedException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "example.invalid/never/pulled",
                    NestedVirtualization = true,
                },
                ct
            )
        );
        Log(e.Message);
        Assert.Contains("NestedVirtualization", e.Message, StringComparison.Ordinal);
    }
}
