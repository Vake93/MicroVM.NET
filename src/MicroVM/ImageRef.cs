namespace MicroVM;

/// <summary>Like <c>docker run --pull</c>.</summary>
public enum PullPolicy
{
    /// <summary>Use the image the tag pointed to when it was last looked up, however old, without asking the registry. Pull it only if it isn't cached.</summary>
    IfMissing,

    /// <summary>
    /// Look the tag up on every start, and download the image only if it changed. Uses the cached image when the registry
    /// can't be reached, limits requests or has an error of its own. If it refuses access, the start fails.
    /// </summary>
    Always,
}

/// <summary>
/// An image in a registry or an archive. The registry in a name decides which servers this process contacts.
/// </summary>
public sealed record ImageRef
{
    private ImageRef(string value, bool isArchive) => (Value, IsArchive) = (value, isArchive);

    /// <summary>The image's name, or the archive's path.</summary>
    public string Value { get; }
    internal bool IsArchive { get; }

    public static implicit operator ImageRef(string reference) => FromRegistry(reference);

    public static ImageRef FromRegistry(string reference) => new(reference, false);

    public static ImageRef FromArchive(string path) => new(path, true);
}

/// <summary>
/// A login for one registry. It is sent only for images in that registry and only when the registry asks for it: to the
/// registry itself, or to the token server it names. <see cref="ToString"/> leaves out the password.
/// </summary>
/// <param name="Registry">
/// The host as in image names, with its port if it has one: <c>ghcr.io</c>, <c>localhost:5000</c>, or <c>docker.io</c>
/// for Docker Hub.
/// </param>
/// <param name="Username">The user name.</param>
/// <param name="Password">The password, or an access token if the registry takes one in its place.</param>
public sealed record RegistryCredentials(string Registry, string Username, string Password)
{
    public override string ToString() =>
        $"{nameof(RegistryCredentials)} {{ Registry = {Registry}, Username = {Username} }}";

    internal RegistryLogin ToLogin() => new(Registry, Username, Password);

    internal void Validate()
    {
        if (Registry is null || !ImageName.IsValidRegistry(Registry))
            throw new ArgumentException(
                $"'{Registry}' is not a registry. Give the host as in image names, such as \"ghcr.io\", without https:// or a path.",
                nameof(Registry)
            );
        // Basic authentication ends the user name at the first colon.
        if (string.IsNullOrEmpty(Username) || Username.Any(c => c == ':' || char.IsControl(c)))
            throw new ArgumentException(
                "The registry user name is empty, or has a colon or a control character in it.",
                nameof(Username)
            );
        if (string.IsNullOrEmpty(Password) || Password.Any(char.IsControl))
            throw new ArgumentException(
                "The registry password is empty, or has a control character in it, such as the line end of the file it was read from.",
                nameof(Password)
            );
    }
}
