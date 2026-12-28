namespace MicroVM.Hosting;

/// <summary>
/// Facts about a Linux host, gathered by <see cref="LinuxHostPlatform"/>, separate so it is testable anywhere.
/// NestedModule is the loaded KVM vendor module (kvm_intel or kvm_amd), NestedOn its <c>nested</c> parameter.
/// </summary>
internal sealed record LinuxHostFacts(
    bool IsSupportedCpu,
    KvmAccess Kvm,
    string UserName,
    bool IsX64 = false,
    string? NestedModule = null,
    bool NestedOn = false
);

internal enum KvmAccess
{
    Available,
    Missing,
    AccessDenied,
    Unusable,
}

internal static class LinuxHostChecks
{
    public static HostCheck Evaluate(LinuxHostFacts f)
    {
        if (!f.IsSupportedCpu)
            return Fail("An x64 or arm64 machine is required.");
        return f.Kvm switch
        {
            KvmAccess.Missing => Fail(
                "KVM is not available: /dev/kvm does not exist. Turn on hardware virtualization (Intel VT-x or AMD-V) "
                    + "in the firmware settings and make sure the kvm_intel or kvm_amd module is loaded. Inside a VM "
                    + "(including WSL2), nested virtualization must be on."
            ),
            KvmAccess.Unusable => Fail(
                "KVM is not usable: /dev/kvm exists but can't be opened. Turn on hardware virtualization (Intel VT-x or "
                    + "AMD-V) in the firmware settings, and see `dmesg | grep kvm` for the reason."
            ),
            KvmAccess.AccessDenied => Fail(
                $"The user '{f.UserName}' can't open /dev/kvm. Add the user to the kvm group, then log in again "
                    + "(in WSL2, restart the distribution with: wsl --terminate <distribution>):\n"
                    + $"    sudo usermod -aG kvm {f.UserName}"
            ),
            _ => new HostCheck(
                true,
                null,
                Shares: true,
                PciPassthrough: false,
                f.IsX64 && f.NestedOn,
                f.IsX64 && f.NestedOn ? null : NoNestedReason(f)
            ),
        };
    }

    private static string NoNestedReason(LinuxHostFacts f)
    {
        if (!f.IsX64)
            return "Nested virtualization needs an x64 host.";
        if (f.NestedModule is not { } m)
            return "Nested virtualization needs the kvm_intel or kvm_amd module, and neither is loaded.";
        return $"KVM's nested virtualization is off on this host. Turn it on (stop all VMs first) with:\n"
            + $"    sudo modprobe -r {m} && sudo modprobe {m} nested=1\n"
            + $"To keep it on after a restart, add \"options {m} nested=1\" to a file in /etc/modprobe.d.";
    }

    private static HostCheck Fail(string reason) => new(false, reason, false, false);
}
