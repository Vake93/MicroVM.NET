using System.ComponentModel;
using System.Diagnostics;

namespace MicroVM.UnitTests.Images;

/// <summary>The docker CLI and the registry pull that the Category=Docker tests share.</summary>
internal static class Docker
{
    /// <summary>For <c>docker --platform</c>: the host's architecture, as in the images we pull.</summary>
    public static string Platform => $"linux/{OciPlatform.Current.Architecture}";

    /// <summary>
    /// Skips with the reason when Docker can't run Linux images. Set MICROVM_REQUIRE_DOCKER=1 to make that a failure: CI
    /// does on Ubuntu, or a runner without Docker would drop these checks without anyone noticing.
    /// </summary>
    public static async Task SkipUnlessLinuxAsync(CancellationToken ct)
    {
        if (await FindProblemAsync(ct) is not { } problem)
            return;
        if (Environment.GetEnvironmentVariable("MICROVM_REQUIRE_DOCKER") == "1")
            Assert.Fail("This job expects Docker with Linux containers: " + problem);
        Assert.Skip(problem);
    }

    /// <summary>null = it runs Linux images.</summary>
    private static async Task<string?> FindProblemAsync(CancellationToken ct)
    {
        try
        {
            string osType = (await RunAsync(ct, "info", "--format", "{{.OSType}}")).Trim();
            // Hosted Windows runners have Docker in Windows-container mode, which can't pull Linux images.
            return osType == "linux" ? null : $"Docker runs containers for '{osType}', not Linux.";
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return $"Docker is not running: {e.Message.Trim()}";
        }
    }

    /// <summary>The docker CLI, with its output streams redirected.</summary>
    public static Process Start(params string[] args)
    {
        ProcessStartInfo psi = new("docker", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        return Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
    }

    public static async Task<string> RunAsync(CancellationToken ct, params string[] args)
    {
        using Process p = Start(args);
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"docker {string.Join(' ', args)} failed: {await stderr}"
            );
        return await stdout;
    }

    /// <summary>Runs a shell script in a new container, with <paramref name="dir"/> read-only at /img.</summary>
    public static Task<string> RunInImageAsync(
        string dir,
        string image,
        string script,
        CancellationToken ct
    ) =>
        RunAsync(
            ct,
            "run",
            "--rm",
            "--platform",
            Platform,
            "-v",
            $"{dir}:/img:ro",
            image,
            "sh",
            "-c",
            script
        );

    /// <summary>Pulls an image from its registry and flattens it. The caller disposes the layers.</summary>
    public static async Task<(
        ResolvedImage Image,
        LayerTars Layers,
        Flattener Tree
    )> PullAndFlattenAsync(string reference, CancellationToken ct)
    {
        BlobStore store = new(
            Path.Combine(Path.GetTempPath(), "microvm-test-cache"),
            HostPlatforms.Current.CreateUserDirectory
        );
        ImageLimits limits = new();
        ResolvedImage image = await new RegistryClient(
            RegistrySession.Shared,
            store,
            limits
        ).PullAsync(ImageName.Parse(reference), OciPlatform.Current, ct);
        LayerTars layers = await new LayerStore(store).PrepareAsync(
            image,
            limits,
            progress: null,
            ct
        );
        try
        {
            await image.RecordTagAsync(ct);
            return (image, layers, await Flattener.BuildAsync(layers, limits, ct));
        }
        catch
        {
            layers.Dispose();
            throw;
        }
    }
}
