using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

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

    public static ManifestDocument Parse(ReadOnlySpan<byte> json, string what)
    {
        ManifestDocument doc = Json.Parse(json, OciJsonContext.Default.ManifestDocument, what);
        // The declared types can't say so, but JSON can put a null in a list.
        if ((doc.Manifests ?? []).Concat(doc.Layers ?? []).Any(d => d is null))
            throw new ImagePipelineException($"The {what} has a null entry.");
        return doc;
    }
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

/// <summary>Source-generated metadata for the image JSON documents: no reflection, so it works under Native AOT and trimming.</summary>
[JsonSourceGenerationOptions(MaxDepth = 32, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ManifestDocument))]
[JsonSerializable(typeof(ImageConfigFile))]
[JsonSerializable(typeof(List<DockerSaveManifestEntry>))]
internal sealed partial class OciJsonContext : JsonSerializerContext { }

internal static class Json
{
    public static T Parse<T>(ReadOnlySpan<byte> data, JsonTypeInfo<T> type, string what)
    {
        try
        {
            return JsonSerializer.Deserialize(data, type)
                ?? throw new ImagePipelineException($"The {what} is empty.");
        }
        catch (JsonException e)
        {
            throw new ImagePipelineException($"The {what} is not valid JSON: {e.Message}", e);
        }
    }
}
