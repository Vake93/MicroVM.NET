using System.Diagnostics;
using System.Runtime.Versioning;

namespace MicroVM.UnitTests.Hosting;

/// <summary>
/// On macOS openvmm inherits its VM's temporary disk, as there is no /proc to open it through. Only that disk: one
/// inherited by another VM's openvmm would keep its space in use until that VM ends.
/// </summary>
// Not alongside other tests: until its exec, a new process also holds their sockets, so ports they closed stay in use.
[CollectionDefinition(nameof(MacTempFileTests), DisableParallelization = true)]
[Collection(nameof(MacTempFileTests))]
public class MacTempFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("microvm-tempfile-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    [SupportedOSPlatform("macos")] // for the analyzer; the guard below skips it elsewhere
    public void AProcessInheritsOnlyTheTemporaryFileItIsGiven()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        MacHostPlatform host = new();
        HostTempFile mine = host.CreateTempFile(_dir, 1 << 20);
        HostTempFile other = host.CreateTempFile(_dir, 1 << 20);
        try
        {
            ProcessStartInfo startInfo = new("/bin/ls", ["/dev/fd"])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            using Process ls = host.StartContained(startInfo, mine.Path);
            string[] open = ls
                .StandardOutput.ReadToEnd()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            ls.WaitForExit();

            Assert.Contains(Path.GetFileName(mine.Path), open);
            Assert.DoesNotContain(Path.GetFileName(other.Path), open);
        }
        finally
        {
            mine.Stream.Dispose();
            other.Stream.Dispose();
        }
    }

    /// <summary>A VM without a temporary disk can start while another VM's disk is inheritable.</summary>
    [Fact]
    [SupportedOSPlatform("macos")]
    public async Task AProcessGivenNoTemporaryFileInheritsNoneFromAStartAtTheSameTime()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        CancellationToken ct = TestContext.Current.CancellationToken;
        MacHostPlatform host = new();
        HostTempFile file = host.CreateTempFile(_dir, 1 << 20);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task withFile = Task.Run(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    ProcessStartInfo startInfo = new("/usr/bin/true")
                    {
                        RedirectStandardInput = true,
                    };
                    using Process p = host.StartContained(startInfo, file.Path);
                    p.WaitForExit();
                }
            },
            ct
        );
        try
        {
            for (int i = 0; i < 200; i++)
            {
                ProcessStartInfo startInfo = new("/bin/ls", ["/dev/fd"])
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                };
                using Process ls = host.StartContained(startInfo, null);
                string[] open = (await ls.StandardOutput.ReadToEndAsync(ct)).Split(
                    '\n',
                    StringSplitOptions.RemoveEmptyEntries
                );
                await ls.WaitForExitAsync(ct);

                Assert.DoesNotContain(Path.GetFileName(file.Path), open);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await withFile;
            file.Stream.Dispose();
        }
    }

    [Fact]
    [SupportedOSPlatform("macos")]
    public void AClosedTemporaryFileCantBeGiven()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        MacHostPlatform host = new();
        HostTempFile file = host.CreateTempFile(_dir, 1 << 20);
        file.Stream.Dispose();
        ProcessStartInfo startInfo = new("/usr/bin/true") { RedirectStandardInput = true };

        Assert.Throws<InvalidOperationException>(() => host.StartContained(startInfo, file.Path));
    }
}
