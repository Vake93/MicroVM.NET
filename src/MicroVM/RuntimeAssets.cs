namespace MicroVM;

/// <summary>
/// Finds openvmm, the kernel and the agent. In order: the MICROVM_RUNTIME_DIR environment variable; the runtime
/// package's files as a build or RID-agnostic publish lays them out (runtimes/win-x64/native next to the app); the
/// app folder itself, where a RID-specific publish (-r win-x64) puts them; and a microvm-runtime folder next to the
/// app (development, build/DevRuntime.targets).
/// </summary>
internal sealed record RuntimeAssets(string OpenVmm, string Kernel, string Agent)
{
    public const string EnvironmentVariable = "MICROVM_RUNTIME_DIR";

    public static RuntimeAssets Locate()
    {
        List<string> candidates = [];
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } env)
            candidates.Add(env);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native"));
        candidates.Add(AppContext.BaseDirectory);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "microvm-runtime"));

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
                + $". Add the runtime package, or set {EnvironmentVariable} to a folder that has them."
        );
    }
}
