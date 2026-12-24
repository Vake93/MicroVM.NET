using System.ComponentModel;

namespace MicroVM.VmTests;

internal static class Docker
{
    /// <summary>Docker is running and can pull Linux images (hosted Windows runners have Windows containers only).</summary>
    public static async Task<bool> AvailableAsync(CancellationToken ct)
    {
        try
        {
            string osType = await RunAsync(ct, "info", "--format", "{{.OSType}}");
            return osType.Trim() == "linux";
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public static async Task<bool> HasImageAsync(string image, CancellationToken ct)
    {
        try
        {
            await RunAsync(ct, "image", "inspect", "--format", "{{.Architecture}}", image);
            return true;
        }
        catch (InvalidOperationException e)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Image {image} not in Docker: {e.Message}"
            );
            return false;
        }
    }

    /// <summary>Returns stdout. A non-zero exit code throws, so a caller can treat it as an answer.</summary>
    public static async Task<string> RunAsync(CancellationToken ct, params string[] args)
    {
        (int exitCode, string stdout, string stderr) = await Tools.CaptureAsync("docker", ct, args);
        if (exitCode != 0)
            throw new InvalidOperationException(
                $"docker {string.Join(' ', args)} failed: {stderr}"
            );
        return stdout;
    }
}
