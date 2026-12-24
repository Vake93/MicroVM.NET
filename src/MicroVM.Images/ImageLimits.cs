namespace MicroVM.Images;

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

    public void CheckLayerCount(int count, string what)
    {
        if (count > MaxLayers)
            throw new ImagePipelineException(
                $"{what} has {count} layers; the limit is {MaxLayers}."
            );
    }

    /// <summary>The error for an image over <see cref="MaxTotalBytes"/> as stored.</summary>
    public ImagePipelineException TooLarge(string what) =>
        new($"{what} is larger than the limit of {MaxTotalBytes} bytes.");
}
