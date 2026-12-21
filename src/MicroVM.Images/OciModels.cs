using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicroVM.Images;

internal static class MediaTypes
{
    public const string OciIndex = "application/vnd.oci.image.index.v1+json";
    public const string OciManifest = "application/vnd.oci.image.manifest.v1+json";
    public const string DockerManifestList =
        "application/vnd.docker.distribution.manifest.list.v2+json";
    public const string DockerManifest = "application/vnd.docker.distribution.manifest.v2+json";

    public static bool IsIndex(string? t) => t is OciIndex or DockerManifestList;

    public static bool IsManifest(string? t) => t is OciManifest or DockerManifest;

    public static readonly string ManifestAccept = string.Join(
        ", ",
        OciIndex,
        DockerManifestList,
        OciManifest,
        DockerManifest
    );
}

internal sealed class Descriptor
{
    [JsonPropertyName("mediaType")]
    public string? MediaType { get; set; }

    [JsonPropertyName("digest")]
    public string Digest { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("platform")]
    public Platform? Platform { get; set; }
}

internal sealed class Platform
{
    [JsonPropertyName("architecture")]
    public string? Architecture { get; set; }

    [JsonPropertyName("os")]
    public string? Os { get; set; }

    [JsonPropertyName("variant")]
    public string? Variant { get; set; }

    public override string ToString() =>
        $"{Os}/{Architecture}" + (Variant is null ? "" : "/" + Variant);
}

/// <summary>An OCI image index or Docker manifest list, or an OCI/Docker manifest. Which one depends on the fields set.</summary>
internal sealed class ManifestDocument
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("mediaType")]
    public string? MediaType { get; set; }

    [JsonPropertyName("manifests")]
    public List<Descriptor>? Manifests { get; set; }

    [JsonPropertyName("config")]
    public Descriptor? Config { get; set; }

    [JsonPropertyName("layers")]
    public List<Descriptor>? Layers { get; set; }
}

internal sealed class ImageConfigFile
{
    [JsonPropertyName("architecture")]
    public string? Architecture { get; set; }

    [JsonPropertyName("os")]
    public string? Os { get; set; }

    [JsonPropertyName("variant")]
    public string? Variant { get; set; }

    [JsonPropertyName("config")]
    public ImageRuntimeConfig? Config { get; set; }

    [JsonPropertyName("rootfs")]
    public RootFs? RootFs { get; set; }
}

internal sealed class ImageRuntimeConfig
{
    [JsonPropertyName("User")]
    public string? User { get; set; }

    [JsonPropertyName("Env")]
    public List<string>? Env { get; set; }

    [JsonPropertyName("Entrypoint")]
    public List<string>? Entrypoint { get; set; }

    [JsonPropertyName("Cmd")]
    public List<string>? Cmd { get; set; }

    [JsonPropertyName("WorkingDir")]
    public string? WorkingDir { get; set; }
}

internal sealed class RootFs
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("diff_ids")]
    public List<string>? DiffIds { get; set; }
}

/// <summary>One entry of a `docker save` manifest.json.</summary>
internal sealed class DockerSaveManifestEntry
{
    [JsonPropertyName("Config")]
    public string? Config { get; set; }

    [JsonPropertyName("RepoTags")]
    public List<string>? RepoTags { get; set; }

    [JsonPropertyName("Layers")]
    public List<string>? Layers { get; set; }
}

internal static class Json
{
    static readonly JsonSerializerOptions Options = new()
    {
        AllowTrailingCommas = false,
        MaxDepth = 32,
    };

    public static T Parse<T>(ReadOnlySpan<byte> data, string what)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(data, Options)
                ?? throw new ImagePipelineException($"The {what} is empty.");
        }
        catch (JsonException e)
        {
            throw new ImagePipelineException($"The {what} is not valid JSON: {e.Message}", e);
        }
    }
}
