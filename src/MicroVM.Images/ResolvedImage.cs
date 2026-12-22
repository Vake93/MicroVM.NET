using System.Runtime.InteropServices;

namespace MicroVM.Images;

/// <summary>An image whose manifest, config and layer blobs are all in the blob store and verified.</summary>
/// <param name="Id">Identifies the image content: the manifest digest, or the config digest for `docker save` archives.</param>
internal sealed record ResolvedImage(
    string Description,
    Digest Id,
    ImageConfigFile Config,
    IReadOnlyList<LayerBlob> Layers
);

/// <param name="BlobPath">The layer as stored, possibly compressed.</param>
/// <param name="DiffId">Digest of the uncompressed tar, from the image config.</param>
internal sealed record LayerBlob(string BlobPath, Digest DiffId);

/// <summary>Size caps for untrusted image data. See SPEC section 11.</summary>
internal sealed record ImageLimits
{
    public long MaxManifestBytes { get; init; } = 4 << 20;
    public long MaxConfigBytes { get; init; } = 16 << 20;
    public long MaxTotalBytes { get; init; } = 20L << 30;
    public int MaxLayers { get; init; } = 256;
}

internal static class HostPlatform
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
        List<string> available =
        [
            .. candidates
                .Select(d => d.Platform)
                .OfType<Platform>()
                .Where(p => p.Os is not null and not "unknown")
                .Select(p => p.ToString())
                .Distinct(),
        ];
        throw new ImagePipelineException(
            $"{what} has no {want} image. Available platforms: {(available.Count == 0 ? "none listed" : string.Join(", ", available))}."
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
