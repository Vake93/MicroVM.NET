// Tools has a method named Path, which hides System.IO.Path inside the class.
using IOPath = System.IO.Path;

namespace MicroVM.VmTests;

/// <summary>Finds the tool executables built next to this test project, and runs programs.</summary>
internal static class Tools
{
    /// <summary>The executable of a project in tests/Tools, e.g. Path("VmApp").</summary>
    public static string Path(string project)
    {
        string exe = HostDriver.Current.ExecutableName(project);
        // A published test folder (dotnet publish -r linux-x64) has the referenced tools next to the tests. A build
        // output folder has only their launchers there, without the .dll, so it must use the tool's own folder.
        string beside = IOPath.Combine(AppContext.BaseDirectory, exe);
        if (
            File.Exists(beside)
            && File.Exists(IOPath.Combine(AppContext.BaseDirectory, project + ".dll"))
        )
            return beside;
        // tests/MicroVM.VmTests/bin/<cfg>/<tfm> -> tests/Tools/<project>/bin/<cfg>/<tfm>/<exe>
        DirectoryInfo dir = new(AppContext.BaseDirectory);
        string tfm = dir.Name;
        string cfg = Up(dir, 1).Name;
        string repo = Up(dir, 5).FullName;
        string path = IOPath.Combine(repo, "tests", "Tools", project, "bin", cfg, tfm, exe);
        Assert.True(File.Exists(path), $"{exe} not found at {path}");
        return path;
    }

    static DirectoryInfo Up(DirectoryInfo dir, int levels)
    {
        for (int i = 0; i < levels; i++)
            dir = dir.Parent
                ?? throw new InvalidOperationException($"{dir.FullName} has no parent folder.");
        return dir;
    }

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
    public static async Task<(int ExitCode, string StdOut, string StdErr)> CaptureAsync(
        string exe,
        CancellationToken ct,
        params string[] args
    )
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
