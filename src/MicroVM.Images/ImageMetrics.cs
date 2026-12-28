using System.Diagnostics.Metrics;

namespace MicroVM.Images;

/// <summary>The one meter all the library's metrics belong to. Their names are public API (SPEC section 5).</summary>
internal static class LibraryMeter
{
    public const string Name = "MicroVM";

    /// <summary>The library's version, such as "1.2.3".</summary>
    public static readonly string? Version = typeof(LibraryMeter)
        .Assembly.GetName()
        .Version?.ToString(3);

    public static readonly Meter Instance = new(Name, Version);
}

internal static class ImageMetrics
{
    private static readonly Counter<long> s_downloadSize =
        LibraryMeter.Instance.CreateCounter<long>(
            "microvm.image.download.size",
            "By",
            "Image layers and configs downloaded from registries."
        );

    /// <summary>Counted as the bytes arrive, so long downloads show, and so do ones that fail and start again.</summary>
    public static void Downloaded(Uri registry, int bytes) =>
        s_downloadSize.Add(
            bytes,
            new KeyValuePair<string, object?>("server.address", registry.Host),
            new KeyValuePair<string, object?>("server.port", registry.Port)
        );
}
