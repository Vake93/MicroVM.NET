namespace MicroVM.Hosting;

/// <summary>Facts about a Windows host, gathered by <see cref="WindowsHostPlatform"/>, separate so it is testable anywhere.</summary>
internal sealed record WindowsHostFacts(
    int Build,
    bool IsX64,
    bool WhpDllPresent,
    bool HypervisorPresent,
    bool FirmwareVirtualizationEnabled,
    bool NestedVirtualization = false
);

internal static class WindowsHostChecks
{
    public const int Windows11FirstBuild = 22000;

    public const string EnableWhpCommand =
        "Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -All";

    private static readonly string EnableWhpHelp =
        "Turn it on by running this in PowerShell as Administrator, then restart Windows:\n"
        + "    "
        + EnableWhpCommand;

    public static HostCheck Evaluate(WindowsHostFacts f)
    {
        if (f.Build < Windows11FirstBuild)
            return Fail(
                $"Windows 11 is required (this is build {f.Build}). Windows 10 is not supported, because OpenVMM needs hypervisor APIs that only Windows 11 has."
            );
        if (!f.IsX64)
            return Fail("An x64 PC is required. Windows on Arm is not supported yet.");
        if (!f.WhpDllPresent)
            return Fail(
                "Windows Hypervisor Platform is not enabled (WinHvPlatform.dll was not found). "
                    + EnableWhpHelp
            );
        if (!f.HypervisorPresent)
        {
            if (!f.FirmwareVirtualizationEnabled)
                return Fail(
                    "Hardware virtualization is turned off in the PC's firmware (BIOS/UEFI). Turn on Intel VT-x or AMD-V (often called \"SVM Mode\") in the firmware settings, then make sure Windows Hypervisor Platform is enabled. "
                        + EnableWhpHelp
                );
            return Fail(
                "Windows Hypervisor Platform is enabled but no hypervisor is running. If you just enabled it, restart Windows. Otherwise check that it is turned on: "
                    + EnableWhpHelp
            );
        }
        return new HostCheck(
            true,
            null,
            Shares: true,
            PciPassthrough: false,
            f.NestedVirtualization,
            f.NestedVirtualization ? null : NoNestedVirtualization
        );
    }

    internal const string NoNestedVirtualization =
        "Windows Hypervisor Platform on this PC doesn't offer nested virtualization. If Windows itself runs in a VM, "
        + "turn on nested virtualization for that VM (for Hyper-V: Set-VMProcessor -ExposeVirtualizationExtensions $true).";

    private static HostCheck Fail(string reason) => new(false, reason, false, false);
}
