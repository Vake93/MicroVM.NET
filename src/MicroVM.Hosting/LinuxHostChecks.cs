namespace MicroVM.Hosting;

/// <summary>Facts about a Linux host, gathered by <see cref="LinuxHostPlatform"/>. Separate so the messages can be tested anywhere.</summary>
internal sealed record LinuxHostFacts(bool IsX64, KvmAccess Kvm, string UserName);

internal enum KvmAccess
{
    Available,
    Missing,
    AccessDenied,
}

internal static class LinuxHostChecks
{
    public static HostCheck Evaluate(LinuxHostFacts f)
    {
        if (!f.IsX64)
            return Fail("An x64 machine is required. Linux on arm64 is not supported yet.");
        return f.Kvm switch
        {
            KvmAccess.Missing => Fail(
                "KVM is not available: /dev/kvm does not exist. Turn on hardware virtualization (Intel VT-x or AMD-V) "
                    + "in the firmware settings and make sure the kvm_intel or kvm_amd module is loaded. Inside a VM "
                    + "(including WSL2), nested virtualization must be on."
            ),
            KvmAccess.AccessDenied => Fail(
                $"The user '{f.UserName}' can't open /dev/kvm. Add the user to the kvm group, then log in again "
                    + "(in WSL2, restart the distribution with: wsl --terminate <distribution>):\n"
                    + $"    sudo usermod -aG kvm {f.UserName}"
            ),
            _ => new HostCheck(true, null, Shares: true, PciPassthrough: false),
        };
    }

    static HostCheck Fail(string reason) => new(false, reason, false, false);
}
