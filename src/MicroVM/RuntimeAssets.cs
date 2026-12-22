using System.Runtime.InteropServices;

namespace MicroVM;

/// <summary>
/// Finds openvmm, the kernel and the agent. When <see cref="LinuxVmOptions.RuntimeDirectory"/> is set, only there.
/// Otherwise, in order: the runtime package's files as a build or RID-agnostic publish lays them out
/// (runtimes/&lt;rid&gt;/native next to the app); the app folder itself, where a RID-specific publish (-r &lt;rid&gt;) puts
/// them; and a microvm-runtime folder next to the app (development, build/DevRuntime.targets).
/// </summary>
internal sealed record RuntimeAssets(string OpenVmm, string Kernel, string Agent)
{
    static bool IsArm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>The runtime package's RID for this host: win-x64, linux-x64 or linux-arm64.</summary>
    static string Rid =>
        OperatingSystem.IsWindows() ? "win-x64"
        : IsArm64 ? "linux-arm64"
        : "linux-x64";

    internal static string OpenVmmName => OperatingSystem.IsWindows() ? "openvmm.exe" : "openvmm";

    /// <summary>The kernel file: an uncompressed ELF on x86_64, a flat <c>Image</c> on arm64 (what OpenVMM loads).</summary>
    internal static string KernelName => IsArm64 ? "Image" : "vmlinux";

    /// <summary>The guest's serial console: 16550 on x86_64, PL011 on arm64.</summary>
    internal static string ConsoleDevice => IsArm64 ? "ttyAMA0" : "ttyS0";

    public static RuntimeAssets Locate(string? directory)
    {
        string[] candidates = directory is not null
            ? [Path.GetFullPath(directory)]
            :
            [
                Path.Combine(AppContext.BaseDirectory, "runtimes", Rid, "native"),
                AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "microvm-runtime"),
            ];

        foreach (string dir in candidates)
        {
            RuntimeAssets assets = new(
                Path.Combine(dir, OpenVmmName),
                Path.Combine(dir, KernelName),
                Path.Combine(dir, "init")
            );
            if (
                File.Exists(assets.OpenVmm)
                && File.Exists(assets.Kernel)
                && File.Exists(assets.Agent)
            )
                return assets;
        }
        throw new LinuxVmException(
            $"The VM runtime files ({OpenVmmName}, {KernelName}, init) were not found. Looked in: "
                + string.Join("; ", candidates)
                + (
                    directory is not null
                        ? $" ({nameof(LinuxVmOptions)}.{nameof(LinuxVmOptions.RuntimeDirectory)})."
                        : $". Add the runtime package, or set {nameof(LinuxVmOptions)}.{nameof(LinuxVmOptions.RuntimeDirectory)} to a folder that has them."
                )
        );
    }
}
