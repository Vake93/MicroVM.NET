// Tools has a method named Path, which hides System.IO.Path inside the class.
using IOPath = System.IO.Path;

namespace MicroVM.VmTests;

/// <summary>Finds the tools this project's build puts next to the tests, and runs programs.</summary>
internal static class Tools
{
    /// <summary>The executable of a single-file app in tests/Tools, e.g. Path("vm-app").</summary>
    public static string Path(string name)
    {
        string exe = HostDriver.Current.ExecutableName(name);
        string path = IOPath.Combine(AppContext.BaseDirectory, "tools", name, exe);
        Assert.True(File.Exists(path), $"{path} not found: build the test project.");
        return path;
    }

    /// <summary>The runtime next to the tests; vm-app has no copy of its own (its --runtime option).</summary>
    public static string RuntimeDirectory =>
        IOPath.Combine(AppContext.BaseDirectory, "microvm-runtime");

    /// <summary>Runs a tool to completion; fails the test on a non-zero exit code. Returns its stdout.</summary>
    public static async Task<string> RunAsync(
        string exe,
        CancellationToken ct,
        params string[] args
    )
    {
        (int exitCode, string stdout, string stderr) = await CaptureAsync(exe, ct, args);
        Assert.True(
            exitCode == 0,
            $"{IOPath.GetFileName(exe)} {string.Join(' ', args)} failed with {exitCode}: {stderr}\nstdout: {stdout}"
        );
        return stdout;
    }

    /// <summary>Runs a program to completion and returns its exit code and output, whatever the code.</summary>
    public static async Task<(
        int ExitCode,
        string StandardOutput,
        string StandardError
    )> CaptureAsync(string exe, CancellationToken ct, params string[] args)
    {
        ProcessStartInfo psi = new(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await stdout, await stderr);
    }
}
