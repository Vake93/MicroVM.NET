using System.Diagnostics.CodeAnalysis;

namespace MicroVM.Images;

/// <summary>
/// Docker Hub's naming rules, which Docker, containerd and Podman apply too. Other registries are used as written.
/// </summary>
internal static class DockerHub
{
    /// <summary>Docker Hub's canonical name. A reference that names no registry means Docker Hub.</summary>
    public const string Name = "docker.io";

    /// <summary>The host that serves Docker Hub's registry API (<c>/v2/...</c>); <c>docker.io</c> itself doesn't.</summary>
    private const string ApiHost = "registry-1.docker.io";

    private static readonly string[] Names = [Name, "index.docker.io", ApiHost];

    /// <summary>Whatever the case: host names don't depend on it.</summary>
    public static bool IsDockerHub(string registry) =>
        Names.Contains(registry, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When <paramref name="registry"/> is one of Docker Hub's names: its canonical name, and the repository with
    /// official images under <c>library/</c> (<c>alpine</c> is <c>library/alpine</c>).
    /// </summary>
    public static bool TryNormalize(
        string registry,
        string repository,
        [NotNullWhen(true)] out string? canonicalRegistry,
        [NotNullWhen(true)] out string? canonicalRepository
    )
    {
        if (!IsDockerHub(registry))
        {
            canonicalRegistry = null;
            canonicalRepository = null;
            return false;
        }
        canonicalRegistry = Name;
        canonicalRepository = repository.Contains('/') ? repository : "library/" + repository;
        return true;
    }

    public static bool TryGetApiHost(string registry, [NotNullWhen(true)] out string? apiHost)
    {
        apiHost = IsDockerHub(registry) ? ApiHost : null;
        return apiHost is not null;
    }
}
