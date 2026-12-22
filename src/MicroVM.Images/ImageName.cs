namespace MicroVM.Images;

/// <summary>A parsed registry reference such as "nginx:alpine" or "ghcr.io/org/app@sha256:...".</summary>
internal sealed record ImageName(string Registry, string Repository, string? Tag, Digest? Digest)
{
    public const string DockerHub = "docker.io";

    /// <summary>The host to talk to. Docker Hub's API lives on a different host from its name.</summary>
    public string ApiHost => Registry == DockerHub ? "registry-1.docker.io" : Registry;

    /// <summary>The tag or digest to request from the registry.</summary>
    public string Reference => Digest?.ToString() ?? Tag ?? "latest";

    public override string ToString() =>
        $"{Registry}/{Repository}"
        + (Tag is null ? "" : ":" + Tag)
        + (Digest is null ? "" : "@" + Digest);

    public static ImageName Parse(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        string s = reference.Trim();
        if (
            s.Length == 0
            || s.Length > 512
            || s.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
        )
            throw new ImagePipelineException($"Invalid image reference '{reference}'.");

        Digest? digest = null;
        int at = s.IndexOf('@');
        if (at >= 0)
        {
            digest = Images.Digest.Parse(s[(at + 1)..]);
            s = s[..at];
        }

        string? tag = null;
        int lastSlash = s.LastIndexOf('/');
        int colon = s.LastIndexOf(':');
        if (colon > lastSlash)
        {
            tag = s[(colon + 1)..];
            s = s[..colon];
            if (!IsValidTag(tag))
                throw new ImagePipelineException(
                    $"Invalid tag '{tag}' in image reference '{reference}'."
                );
        }

        string registry;
        string repository;
        int firstSlash = s.IndexOf('/');
        string? first = firstSlash < 0 ? null : s[..firstSlash];
        if (
            first is not null
            && (first.Contains('.') || first.Contains(':') || first == "localhost")
        )
        {
            registry = first;
            repository = s[(firstSlash + 1)..];
        }
        else
        {
            registry = DockerHub;
            repository = s;
        }
        if (registry is "index.docker.io" or "registry-1.docker.io")
            registry = DockerHub;
        if (registry == DockerHub && !repository.Contains('/'))
            repository = "library/" + repository;

        if (!IsValidRegistry(registry))
            throw new ImagePipelineException(
                $"Invalid registry '{registry}' in image reference '{reference}'."
            );
        if (!IsValidRepository(repository))
            throw new ImagePipelineException(
                $"Invalid repository '{repository}' in image reference '{reference}'."
            );
        if (tag is null && digest is null)
            tag = "latest";
        return new ImageName(registry, repository, tag, digest);
    }

    static bool IsValidTag(string tag) =>
        tag.Length is > 0 and <= 128
        && (char.IsAsciiLetterOrDigit(tag[0]) || tag[0] == '_')
        && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>host or host:port, where the port is numeric.</summary>
    static bool IsValidRegistry(string registry)
    {
        int colon = registry.LastIndexOf(':');
        string host = colon < 0 ? registry : registry[..colon];
        if (
            colon >= 0
            && !(
                registry.Length - colon - 1 is > 0 and <= 5
                && registry[(colon + 1)..].All(char.IsAsciiDigit)
            )
        )
            return false;
        return host.Length > 0 && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-');
    }

    static bool IsValidRepository(string repo) =>
        repo.Length > 0
        && repo.Split('/')
            .All(part =>
                part.Length > 0
                && char.IsAsciiLetterLower(part[0]) | char.IsAsciiDigit(part[0])
                && part.All(c =>
                    char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-'
                )
            );
}
