using System.Runtime.InteropServices;

namespace MicroVM;

/// <summary>
/// Finds openvmm, the kernel and the agent: only in <see cref="LinuxVmOptions.RuntimeDirectory"/> when set, else in
/// runtimes/&lt;rid&gt;/native, the app folder (RID-specific publish) or microvm-runtime (build/DevRuntime.targets).
/// </summary>
internal sealed record RuntimeAssets(string OpenVmm, string Kernel, string Agent)
{
    internal static bool IsArm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>The kernel file: an uncompressed ELF on x86_64, a flat <c>Image</c> on arm64 (what OpenVMM loads).</summary>
    internal static string KernelName => IsArm64 ? "Image" : "vmlinux";

    /// <summary>The guest's serial console: 16550 on x86_64, PL011 on arm64.</summary>
    internal static string ConsoleDevice => IsArm64 ? "ttyAMA0" : "ttyS0";

    public static RuntimeAssets Locate(string? directory, IHostPlatform host)
    {
        string[] candidates = directory is not null
            ? [Path.GetFullPath(directory)]
            :
            [
                Path.Combine(AppContext.BaseDirectory, "runtimes", host.RuntimeId, "native"),
                AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "microvm-runtime"),
            ];

        foreach (string dir in candidates)
        {
            RuntimeAssets assets = new(
                Path.Combine(dir, host.OpenVmmFileName),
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
            $"The VM runtime files ({host.OpenVmmFileName}, {KernelName}, init) were not found. Looked in: "
                + string.Join("; ", candidates)
                + (
                    directory is not null
                        ? $" ({nameof(LinuxVmOptions)}.{nameof(LinuxVmOptions.RuntimeDirectory)})."
                        : $". Add the runtime package, or set {nameof(LinuxVmOptions)}.{nameof(LinuxVmOptions.RuntimeDirectory)} to a folder that has them."
                )
        );
    }
}
