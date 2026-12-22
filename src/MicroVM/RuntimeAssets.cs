namespace MicroVM;

/// <summary>
/// Finds openvmm, the kernel and the agent. When <see cref="LinuxVmOptions.RuntimeDirectory"/> is set, only there.
/// Otherwise, in order: the runtime package's files as a build or RID-agnostic publish lays them out
/// (runtimes/win-x64/native next to the app); the app folder itself, where a RID-specific publish (-r win-x64) puts
/// them; and a microvm-runtime folder next to the app (development, build/DevRuntime.targets).
/// </summary>
internal sealed record RuntimeAssets(string OpenVmm, string Kernel, string Agent)
{
    public static RuntimeAssets Locate(string? directory)
    {
        List<string> candidates = directory is not null
            ? [Path.GetFullPath(directory)]
            :
            [
                Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"),
                AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "microvm-runtime"),
            ];

        foreach (string dir in candidates)
        {
            RuntimeAssets assets = new(
                Path.Combine(dir, "openvmm.exe"),
                Path.Combine(dir, "vmlinux"),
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
            "The MicroVM runtime files (openvmm.exe, vmlinux, init) were not found. Looked in: "
                + string.Join("; ", candidates)
                + (
                    directory is not null
                        ? $" ({nameof(LinuxVmOptions)}.{nameof(LinuxVmOptions.RuntimeDirectory)})."
                        : $". Add the runtime package, or set {nameof(LinuxVmOptions)}.{nameof(LinuxVmOptions.RuntimeDirectory)} to a folder that has them."
                )
        );
    }
}
