using System.Runtime.InteropServices;

namespace MicroVM.Images;

/// <summary>An image whose manifest and config are verified. Its layers are fetched only to convert it.</summary>
/// <param name="Id">Identifies the image content: the manifest digest, or the config digest for `docker save` archives.</param>
/// <param name="DiffIds">Digests of the uncompressed layer tars, from the image config, in layer order.</param>
internal sealed record ResolvedImage(
    string Description,
    Digest Id,
    ImageConfigFile Config,
    IReadOnlyList<Digest> DiffIds,
    ILayerBlobs Layers
)
{
    /// <summary>The config's layer digests, which must be as many as the manifest's layers.</summary>
    public static Digest[] ParseDiffIds(ImageConfigFile config, int layers, string what)
    {
        List<string> diffIds = config.RootFs?.DiffIds ?? [];
        if (diffIds.Count != layers)
            throw new ImagePipelineException(
                $"{what}: the config lists {diffIds.Count} layer diff IDs but the manifest has {layers} layers."
            );
        return [.. diffIds.Select(Digest.Parse)];
    }
}

/// <summary>An image's layers as stored, possibly compressed.</summary>
internal interface ILayerBlobs
{
    /// <summary>The path of a layer in the blob store, after fetching it if it isn't there. Safe to call in parallel.</summary>
    Task<string> FetchAsync(int index, CancellationToken ct);
}

/// <summary>Size caps for untrusted image data. See SPEC section 11.</summary>
internal sealed record ImageLimits
{
    public long MaxManifestBytes { get; init; } = 4 << 20;
    public long MaxConfigBytes { get; init; } = 16 << 20;
    public long MaxTotalBytes { get; init; } = 20L << 30;
    public int MaxLayers { get; init; } = 256;
    public int MaxEntries { get; init; } = 2_000_000;

    /// <summary>One PAX or long-name tar header: extended attributes, long paths.</summary>
    public long MaxExtendedHeaderBytes { get; init; } = 1 << 20;
    public long MaxTotalExtendedHeaderBytes { get; init; } = 256 << 20;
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
