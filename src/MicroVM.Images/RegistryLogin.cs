using System.Net.Http.Headers;

namespace MicroVM.Images;

/// <summary>A user name and password (or access token) for one registry.</summary>
internal sealed record RegistryLogin(string Registry, string Username, string Password)
{
    /// <summary>Whether the image is in this login's registry. No other registry gets to see the login.</summary>
    public bool IsFor(ImageName name) =>
        DockerHub.IsDockerHub(Registry)
            ? DockerHub.IsDockerHub(name.Registry)
            : Registry.Equals(name.Registry, StringComparison.OrdinalIgnoreCase);

    public AuthenticationHeaderValue ToBasicHeader() =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}")));

    /// <summary>Without the password.</summary>
    public override string ToString() => $"{Username} at {Registry}";
}
