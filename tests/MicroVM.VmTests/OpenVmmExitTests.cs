using MicroVM.Hosting;

namespace MicroVM.VmTests;

/// <summary>How openvmm itself ends. Starts its management server only, so these need no hypervisor.</summary>
[Trait("Category", "Vm")]
public class OpenVmmExitTests
{
    /// <summary>
    /// When the app ends, so do openvmm's input and log pipes. It must still exit cleanly: a failed log write used to
    /// panic (patch 0006).
    /// </summary>
    [Fact]
    public async Task ExitsCleanlyWhenTheAppIsGone()
    {
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(30));
        DirectoryInfo folder = Directory.CreateTempSubdirectory("mvm");
        string path = Path.Combine(
            AppContext.BaseDirectory,
            "microvm-runtime",
            HostPlatforms.Current.OpenVmmFileName
        );
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            UnixHost.EnsureExecutable(path); // git has it without execute permission
        ProcessStartInfo start = new(path)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--rpc");
        start.ArgumentList.Add($"path={Path.Combine(folder.FullName, "m.sock")},transport=grpc");
        start.ArgumentList.Add("--quit-on-stdin-eof");
        using Process openvmm = new() { StartInfo = start };
        openvmm.Start();
        try
        {
            await openvmm.StandardOutput.ReadToEndAsync(ct); // it closes this once it is ready
            openvmm.StandardError.Close();
            openvmm.StandardInput.Close();
            await openvmm.WaitForExitAsync(ct);
            Assert.Equal(0, openvmm.ExitCode);
        }
        finally
        {
            if (!openvmm.HasExited)
            {
                openvmm.Kill();
                await openvmm.WaitForExitAsync(CancellationToken.None);
            }
            folder.Delete(recursive: true);
        }
    }
}
