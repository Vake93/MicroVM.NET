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
