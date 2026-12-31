using System.Diagnostics;

namespace MicroVM.UnitTests.Hosting;

public class ContainedEnvironmentTests
{
    /// <summary>This app's variables can hold secrets, which openvmm has no use for.</summary>
    [Fact]
    public async Task AContainedProcessGetsOnlyTheVariablesOpenVmmNeeds()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        // The start info stands for this process's environment, which other tests use at the same time.
        ProcessStartInfo startInfo = OperatingSystem.IsWindows()
            ? new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c set")
            : new("/usr/bin/env");
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.Environment["MICROVM_TEST_SECRET"] = "secret";
        startInfo.Environment["OPENVMM_LOG"] = "error";
        startInfo.Environment[OperatingSystem.IsWindows() ? "TEMP" : "TMPDIR"] = "temp folder";

        using Process process = HostPlatforms.Current.StartContained(startInfo, null);
        process.StandardInput.Close();
        string output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        Assert.DoesNotContain("secret", output, StringComparison.OrdinalIgnoreCase);
        List<string> names =
        [
            .. output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line[..line.IndexOf('=', StringComparison.Ordinal)]),
        ];
        Assert.Contains("OPENVMM_LOG", names);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("SystemRoot", names, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("TEMP", names);
        }
        else
            Assert.Contains("TMPDIR", names);
        // cmd.exe sets the last three itself.
        string[] allowed =
        [
            "SystemRoot",
            "TEMP",
            "TMP",
            "TMPDIR",
            "LD_LIBRARY_PATH",
            "OPENVMM_LOG",
            "OPENVMM_LOG_SPANS",
            "OPENVMM_DISABLE_TRACING_RATELIMITS",
            "RUST_BACKTRACE",
            "RUST_LIB_BACKTRACE",
            "COMSPEC",
            "PATHEXT",
            "PROMPT",
        ];
        Assert.Empty(names.Except(allowed, StringComparer.OrdinalIgnoreCase));
    }
}
