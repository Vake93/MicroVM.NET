using System.Runtime.InteropServices;

namespace MicroVM.Images;

/// <summary>Which OCI platform this host runs, and matching images to it.</summary>
internal static class OciPlatform
{
    /// <summary>The OCI platform matching this host's CPU. Images for other architectures are out of scope.</summary>
    public static Platform Current =>
        new()
        {
            Os = "linux",
            Architecture = RuntimeInformation.OSArchitecture switch
            {
                Architecture.X64 => "amd64",
                Architecture.Arm64 => "arm64",
                var a => throw new PlatformNotSupportedException(
                    $"Unsupported host architecture {a}."
                ),
            },
        };

    public static bool Matches(Platform? p, Platform want) =>
        p is not null
        && p.Os == want.Os
        && p.Architecture == want.Architecture
        && (want.Architecture != "arm64" || p.Variant is null or "v8");

    /// <summary>Pick the manifest for the host from an index, or fail listing what is available.</summary>
    public static Descriptor Select(ManifestDocument index, Platform want, string what)
    {
        List<Descriptor> candidates = index.Manifests ?? [];
        Descriptor? match = candidates.FirstOrDefault(d => Matches(d.Platform, want));
        if (match is not null)
            return match;
        string[] available =
        [
            .. candidates
                .Select(d => d.Platform)
                .OfType<Platform>()
                .Where(p => p.Os is not null and not "unknown")
                .Select(p => p.ToString())
                .Distinct(),
        ];
        throw new ImagePipelineException(
            $"{what} has no {want} image. Available platforms: {(available.Length == 0 ? "none listed" : string.Join(", ", available))}."
        );
    }

    public static void CheckConfig(ImageConfigFile config, Platform want, string what)
    {
        if (
            config.Os is not null && config.Os != want.Os
            || config.Architecture is not null && config.Architecture != want.Architecture
        )
            throw new ImagePipelineException(
                $"{what} is for {config.Os}/{config.Architecture}, but this host needs {want}. Running images for another architecture is not supported."
            );
    }
}
