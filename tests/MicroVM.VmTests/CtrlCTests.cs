// Tools has a method named Path, which hides System.IO.Path inside the class.
using IOPath = System.IO.Path;

namespace MicroVM.VmTests;

/// <summary>M2: Ctrl+C in a console app shuts the VM down cleanly.</summary>
[Trait("Category", "Vm")]
public class CtrlCTests
{
    [Fact]
    public async Task CtrlCInAConsoleAppStopsTheVmCleanly()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows console test.");
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        string log = Path.Combine(Path.GetTempPath(), $"microvm-ctrlc-{Guid.NewGuid():N}.log");
        HashSet<string> dirsBefore = LifecycleTests.RunDirectories();
        string ctrlc = Tools.Path("tests\\Tools", "CtrlC", "CtrlC.exe");

        // The sample gets its own hidden console with Ctrl+C enabled, as in a user's terminal (see the helper).
        string started = await Tools.RunAsync(
            ctrlc,
            ct,
            "start",
            Tools.Path("samples", "Run", "Run.exe"),
            "--log",
            log,
            "alpine",
            "--",
            "sh",
            "-c",
            "trap 'exit 0' TERM; while :; do sleep 0.05; done"
        );
        using Process run = Process.GetProcessById(
            int.Parse(started.Trim(), CultureInfo.InvariantCulture)
        );
        _ = run.SafeHandle; // open the handle now: once the process has exited it can no longer be opened to read the exit code
        try
        {
            await WaitForAsync(
                () => ReadLog(log).Contains("Ready.", StringComparison.Ordinal),
                TimeSpan.FromMinutes(2),
                ct,
                () => $"The sample did not get ready. Log:\n{ReadLog(log)}"
            );
            using Process openvmm = ContainmentTests
                .ChildProcessIds(run.Id)
                .Select(ContainmentTests.TryGetProcess)
                .OfType<Process>()
                .Single(p => p.ProcessName == "openvmm");

            await Tools.RunAsync(ctrlc, ct, "send", run.Id.ToString(CultureInfo.InvariantCulture));

            await run.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            string text = ReadLog(log);
            int exitCode = ContainmentTests.ExitCodeOf(run);
            Assert.True(exitCode == 0, $"Exit code {exitCode}. Log:\n{text}");
            Assert.Contains("Ctrl+C: stopping the VM", text, StringComparison.Ordinal);
            Assert.Contains("Stopped.", text, StringComparison.Ordinal);
            Assert.True(
                openvmm.WaitForExit(TimeSpan.FromSeconds(5)),
                "openvmm is still running after the sample exited."
            );
            Assert.Empty(LifecycleTests.RunDirectories().Except(dirsBefore));
        }
        catch (TimeoutException)
        {
            Assert.Fail($"The sample did not exit within 30 s of Ctrl+C. Log:\n{ReadLog(log)}");
        }
        finally
        {
            if (!run.HasExited)
                run.Kill(entireProcessTree: true);
            File.Delete(log);
        }
    }

    static string ReadLog(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    static async Task WaitForAsync(
        Func<bool> condition,
        TimeSpan timeout,
        CancellationToken ct,
        Func<string> message
    )
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > timeout)
                Assert.Fail(message());
            await Task.Delay(100, ct);
        }
    }
}

/// <summary>Finds and runs the sample and tool executables built next to this test project.</summary>
internal static class Tools
{
    public static string Path(string folder, string project, string exe)
    {
        if (!OperatingSystem.IsWindows() && exe.EndsWith(".exe", StringComparison.Ordinal))
            exe = exe[..^4];
        // A published test folder (dotnet publish -r linux-x64) has the referenced samples next to the tests. A build
        // output folder has only their launchers there, without the .dll, so it must use the sample's own folder.
        string beside = IOPath.Combine(AppContext.BaseDirectory, exe);
        if (
            File.Exists(beside)
            && File.Exists(IOPath.Combine(AppContext.BaseDirectory, project + ".dll"))
        )
            return beside;
        // tests/MicroVM.VmTests/bin/<cfg>/<tfm> -> <folder>/<project>/bin/<cfg>/<tfm>/<exe>
        DirectoryInfo dir = new(AppContext.BaseDirectory);
        string tfm = dir.Name;
        string cfg = Up(dir, 1).Name;
        string repo = Up(dir, 5).FullName;
        string path = IOPath.Combine(repo, folder, project, "bin", cfg, tfm, exe);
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
        Assert.True(
            p.ExitCode == 0,
            $"{IOPath.GetFileName(exe)} {string.Join(' ', args)} failed with {p.ExitCode}: {await stderr}"
        );
        return await stdout;
    }
}
