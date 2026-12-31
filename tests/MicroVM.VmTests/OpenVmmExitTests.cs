using MicroVM.Hosting;
using MicroVM.OpenVmm;

namespace MicroVM.VmTests;

/// <summary>How openvmm itself ends. Starts its management server only, so these need no hypervisor.</summary>
[Trait("Category", "Vm")]
public class OpenVmmExitTests
{
    private static string OpenVmmPath =>
        Path.Combine(
            AppContext.BaseDirectory,
            "microvm-runtime",
            HostPlatforms.Current.OpenVmmFileName
        );

    /// <summary>
    /// When the app ends, so do openvmm's input and log pipes. It must still exit cleanly: a failed log write used to
    /// panic (patch 0006).
    /// </summary>
    [Fact]
    public async Task ExitsCleanlyWhenTheAppIsGone()
    {
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(30));
        DirectoryInfo folder = Directory.CreateTempSubdirectory("mvm");
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            UnixHost.EnsureExecutable(OpenVmmPath); // git has it without execute permission
        ProcessStartInfo start = new(OpenVmmPath)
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

    /// <summary>
    /// A start cancelled before openvmm listens: it can't be asked to quit yet, so waiting for its exit would take the
    /// whole 5 s of that step.
    /// </summary>
    [Fact]
    public async Task ACancelBeforeItListensEndsItAtOnce()
    {
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromSeconds(30));
        HashSet<string> foldersBefore = RunFolders.Snapshot();
        TaskCompletionSource<VmSpec> spec = new();
        // More than once: asking it to quit would work the first time, as a process's first gRPC call is slow.
        for (int i = 0; i < 3; i++)
        {
            Stopwatch watch = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                OpenVmmInstance.CreateAsync(
                    HostPlatforms.Current,
                    OpenVmmPath,
                    spec.Task,
                    tempDiskPath: null,
                    new CancellationToken(canceled: true)
                )
            );
            Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(4));
        }
        await HostDriver.AssertNoOwnOpenVmmAsync(ct);
        await RunFolders.AssertNoneLeftBehindAsync(foldersBefore, ct);
    }
}
