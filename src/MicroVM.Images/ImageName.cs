using System.Globalization;

namespace MicroVM.Images;

/// <summary>A parsed registry reference such as "nginx:alpine" or "ghcr.io/org/app@sha256:...".</summary>
internal sealed record ImageName(string Registry, string Repository, string? Tag, Digest? Digest)
{
    /// <summary>The host to send registry API requests to: <see cref="Registry"/>, unless Docker Hub says otherwise.</summary>
    public string ApiHost => DockerHub.TryGetApiHost(Registry, out string? hub) ? hub : Registry;

    /// <summary>The tag or digest to request from the registry.</summary>
    public string Reference => Digest?.ToString() ?? Tag ?? "latest";

    public static ImageName Parse(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        string s = reference.Trim();
        if (
            s.Length == 0
            || s.Length > 512
            || s.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
        )
            throw Invalid("", reference);

        Digest? digest = null;
        int at = s.IndexOf('@');
        if (at >= 0)
        {
            digest = Images.Digest.Parse(s[(at + 1)..]);
            s = s[..at];
        }

        (string name, string? tag) = SplitTag(s);
        if (tag is not null && !IsValidTag(tag))
            throw Invalid($"tag '{tag}' in ", reference);

        (string registry, string repository) = SplitRegistry(name);
        if (!IsValidRegistry(registry))
            throw Invalid($"registry '{registry}' in ", reference);
        if (!IsValidRepository(repository))
            throw Invalid($"repository '{repository}' in ", reference);
        if (tag is null && digest is null)
            tag = "latest";
        return new ImageName(registry, repository, tag, digest);
    }

    /// <summary>host or host:port. As in Docker, each part of the host starts and ends with a letter or digit.</summary>
    public static bool IsValidRegistry(string registry)
    {
        int colon = registry.LastIndexOf(':');
        if (
            colon >= 0
            && !(
                ushort.TryParse(
                    registry.AsSpan(colon + 1),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out ushort port
                )
                && port != 0
            )
        )
            return false;
        string host = colon < 0 ? registry : registry[..colon];
        return host.Split('.')
            .All(label =>
                label.Length > 0
                && char.IsAsciiLetterOrDigit(label[0])
                && char.IsAsciiLetterOrDigit(label[^1])
                && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            );
    }

    public override string ToString() =>
        $"{Registry}/{Repository}"
        + (Tag is null ? "" : ":" + Tag)
        + (Digest is null ? "" : "@" + Digest);

    private static ImagePipelineException Invalid(string part, string reference)
    {
        bool isPath =
            reference.StartsWith('.') || reference.StartsWith('/') || reference.Contains('\\');
        return new(
            $"Invalid {part}image reference '{reference}'."
                + (isPath ? " For a file from `docker save`, use ImageRef.FromArchive." : "")
        );
    }

    /// <summary>A tag follows the last ':', unless a '/' comes after it: then the ':' is a registry's port.</summary>
    private static (string Name, string? Tag) SplitTag(string s)
    {
        int colon = s.LastIndexOf(':');
        return colon > s.LastIndexOf('/') ? (s[..colon], s[(colon + 1)..]) : (s, null);
    }

    private static (string Registry, string Repository) SplitRegistry(string name)
    {
        // The first part is a registry only if it looks like a host: "ghcr.io/x", "localhost:5000/x", "localhost/x".
        // Without one, the reference names Docker Hub.
        string registry = DockerHub.Name;
        string repository = name;
        int slash = name.IndexOf('/');
        if (
            slash > 0
            && name[..slash] is string first
            && (first.Contains('.') || first.Contains(':') || first == "localhost")
        )
        {
            registry = first;
            repository = name[(slash + 1)..];
        }
        return DockerHub.TryNormalize(
            registry,
            repository,
            out string? hubRegistry,
            out string? hubRepository
        )
            ? (hubRegistry, hubRepository)
            : (registry, repository);
    }

    private static bool IsValidTag(string tag) =>
        tag.Length is > 0 and <= 128
        && (char.IsAsciiLetterOrDigit(tag[0]) || tag[0] == '_')
        && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    private static bool IsValidRepository(string repo) =>
        repo.Length > 0
        && repo.Split('/')
            .All(part =>
                part.Length > 0
                && (char.IsAsciiLetterLower(part[0]) || char.IsAsciiDigit(part[0]))
                && part.All(c =>
                    char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-'
                )
            );
}
