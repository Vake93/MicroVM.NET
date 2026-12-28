namespace MicroVM.Hosting;

/// <summary>Facts about a macOS host, gathered by <see cref="MacHostPlatform"/>, separate so it is testable anywhere.</summary>
/// <param name="IsArm64">This process runs as arm64.</param>
/// <param name="Translated">This process is x64 under Rosetta, so the Mac itself has Apple silicon.</param>
/// <param name="HypervisorSupported">kern.hv_support: Hypervisor.framework can run VMs here.</param>
internal sealed record MacHostFacts(
    bool IsArm64,
    bool Translated,
    Version OsVersion,
    bool HypervisorSupported
);

internal static class MacHostChecks
{
    /// <summary>The oldest macOS that OpenVMM's Hypervisor.framework backend supports.</summary>
    public static readonly Version MinimumVersion = new(13, 0);

    public static HostCheck Evaluate(MacHostFacts f)
    {
        if (!f.IsArm64 && f.Translated)
            return Fail(
                "This app runs as x64 under Rosetta. VMs need it to run as arm64: use an arm64 .NET (the default on Apple silicon)."
            );
        if (!f.IsArm64)
            return Fail("A Mac with Apple silicon is required. Intel Macs are not supported.");
        if (f.OsVersion < MinimumVersion)
            return Fail(
                $"macOS {MinimumVersion.Major} or later is required; this Mac has macOS {f.OsVersion}."
            );
        if (!f.HypervisorSupported)
            return Fail(
                "Hypervisor.framework is not available on this Mac (sysctl kern.hv_support is 0). Inside a VM, the "
                    + "VM must offer nested virtualization."
            );
        return new HostCheck(
            true,
            null,
            Shares: true,
            PciPassthrough: false,
            NestedVirtualization: false,
            "Nested virtualization isn't available on macOS hosts."
        );
    }

    private static HostCheck Fail(string reason) => new(false, reason, false, false);
}
