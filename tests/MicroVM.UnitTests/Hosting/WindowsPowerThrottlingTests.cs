using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.UnitTests.Hosting;

[SupportedOSPlatform("windows")]
public sealed class WindowsPowerThrottlingTests
{
    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 1; // PROCESS_POWER_THROTTLING_EXECUTION_SPEED

    [Fact]
    public void AContainedProcessIsNotPowerThrottled()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows host platform.");
        // sort reads its input to the end, so it stays up until the pipe closes.
        ProcessStartInfo startInfo = new(Path.Combine(Environment.SystemDirectory, "sort.exe"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        using Process process = new WindowsHostPlatform().StartContained(startInfo, null);
        try
        {
            PowerThrottling state = new() { Version = 1 };
            if (
                !GetProcessInformation(
                    process.SafeHandle,
                    ProcessPowerThrottling,
                    ref state,
                    Marshal.SizeOf<PowerThrottling>()
                )
            )
                throw new Win32Exception();
            // Controlled by us and off. Without the control bit, Windows decides.
            Assert.Equal(ExecutionSpeed, state.ControlMask & ExecutionSpeed);
            Assert.Equal(0u, state.StateMask & ExecutionSpeed);
        }
        finally
        {
            process.Kill();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(
        SafeHandle process,
        int informationClass,
        ref PowerThrottling information,
        int size
    );
}
