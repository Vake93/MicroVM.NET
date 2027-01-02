using System.Runtime.InteropServices;

namespace MicroVM.Images;

/// <summary>Which OCI platform this host runs, and matching images to it.</summary>
internal static class OciPlatform
{
    /// <summary>How many indexes may lead to an image, one in the other. <c>docker buildx</c> writes two.</summary>
    internal const int MaxIndexes = 5;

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

    /// <summary>
    /// The image manifest that a registry's or an archive's document leads to: itself, or the host platform's if it is an
    /// index, which can list other indexes.
    /// </summary>
    /// <param name="doc">The first document.</param>
    /// <param name="digest">The digest of <paramref name="doc"/>.</param>
    /// <param name="want">The host's platform.</param>
    /// <param name="what">The image, for errors.</param>
    /// <param name="loadAsync">Gets a manifest, checked against its digest.</param>
    public static async Task<(ManifestDocument Doc, Digest Digest)> FollowIndexesAsync(
        ManifestDocument doc,
        Digest digest,
        Platform want,
        string what,
        Func<Digest, Task<byte[]>> loadAsync
    )
    {
        for (int indexes = 0; IsIndex(doc); indexes++)
        {
            if (indexes == MaxIndexes)
                throw new ImagePipelineException($"{what}: image indexes are nested too deeply.");
            Descriptor chosen = Select(doc, want, what);
            digest = Digest.Parse(chosen.Digest);
            byte[] bytes = await loadAsync(digest).ConfigureAwait(false);
            BlobStore.CheckSize(digest, bytes.Length, chosen.Size);
            doc = ManifestDocument.Parse(bytes, $"manifest {digest} of {what}");
        }
        return (doc, digest);
    }

    private static bool IsIndex(ManifestDocument d) =>
        MediaTypes.IsIndex(d.MediaType) || (d.Manifests is not null && d.Config is null);

    /// <summary>Pick the manifest for the host from an index, or fail listing what is available.</summary>
    private static Descriptor Select(ManifestDocument index, Platform want, string what)
    {
        List<Descriptor> candidates = index.Manifests ?? [];
        if (candidates.Count == 0)
            throw new ImagePipelineException($"{what} contains no images.");
        // The only one may have no platform. If it's for another one, its config says so.
        if (candidates is [{ Platform: null } only])
            return only;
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
