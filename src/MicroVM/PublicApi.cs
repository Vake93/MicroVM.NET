// The v1 public API, as listed in SPEC section 5. Everything else is internal.
using System.Net;
using System.Net.Sockets;

namespace MicroVM;

public sealed record LinuxVmOptions
{
    /// <summary>What the kernel and the agent need.</summary>
    internal const int MinMemoryMb = 128;

    public required ImageRef Image { get; init; }

    /// <summary>When a tag is looked up in its registry. No effect on archives and on images named by digest.</summary>
    public PullPolicy Pull { get; init; } = PullPolicy.IfMissing;

    /// <summary>For private images. null = pull anonymously. Not used for archives, nor for a cached image unless <see cref="Pull"/> asks the registry.</summary>
    public RegistryCredentials? RegistryCredentials { get; init; }

    /// <summary>
    /// Virtual CPUs: at most 64, or 512 on arm64, the most the guest's kernel can use. It may be more than the host has.
    /// </summary>
    public int Cpus { get; init; } = 1;

    /// <summary>
    /// The guest's memory: at least 128, at most what the host has. Files it writes outside shares are kept in it too,
    /// unless there is a <see cref="TempDisk"/>.
    /// </summary>
    public int MemoryMb { get; init; } = 512;

    /// <summary>
    /// The main process's arguments, like those after the image in <c>docker run</c>: they replace the image's Cmd and go
    /// to its Entrypoint, or are the whole command if there is none. null = the image's Cmd. Empty = none.
    /// </summary>
    public IReadOnlyList<string>? Command { get; init; }

    /// <summary>
    /// Replaces the image's Entrypoint, like <c>docker run --entrypoint</c>. The image's Cmd is then not used either: give
    /// a <see cref="Command"/> if you need one. null = the image's. Empty = none, so that <see cref="Command"/> runs as it
    /// is.
    /// </summary>
    public IReadOnlyList<string>? Entrypoint { get; init; }

    /// <summary>
    /// false = boot the VM without running the image's own process, to run only commands in it. Can't be combined with a
    /// <see cref="Command"/> or an <see cref="Entrypoint"/>.
    /// </summary>
    public bool StartMainProcess { get; init; } = true;
    public IDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>();
    public string? WorkingDirectory { get; init; }

    public string? User { get; init; }

    /// <summary>null = no network device.</summary>
    public NetworkOptions? Network { get; init; } = new();

    public IList<Share> Shares { get; init; } = [];

    /// <summary>
    /// Functions of this app that programs in the guest can run as commands, for example a script that needs a secret or
    /// saves a result. They need no network. See <see cref="HostCommandCollection"/>.
    /// </summary>
    public HostCommandCollection HostCommands { get; init; } = [];

    /// <summary>
    /// A disk for the files the guest writes to <c>/</c> and <c>/tmp</c>, for when they don't fit in its memory. null =
    /// keep them in memory. Disposing the VM doesn't dispose the disk.
    /// </summary>
    public TempDisk? TempDisk { get; init; }

    /// <summary>
    /// Exposes hardware virtualization (Intel VT-x or AMD-V) to the guest, so code in it can run its own VMs through
    /// <c>/dev/kvm</c>. x64 hosts only: <c>LinuxVm.StartAsync</c> throws <see cref="HostNotSupportedException"/>
    /// where <see cref="HostCapabilities.NestedVirtualization"/> is false. The inner VMs' memory comes out of
    /// <see cref="MemoryMb"/>, so raise it. Off by default: the guest's device I/O is a little slower with it on.
    /// </summary>
    public bool NestedVirtualization { get; init; }

    /// <summary>From boot until the main process has started. Excludes pulling and converting the image.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The folder that holds <c>openvmm</c> (<c>openvmm.exe</c> on Windows), the kernel (<c>vmlinux</c>;
    /// <c>Image</c> on arm64) and <c>init</c>. null = where the runtime package puts them: <c>runtimes/&lt;rid&gt;/native</c>
    /// next to the app, or the app folder itself.
    /// </summary>
    public string? RuntimeDirectory { get; init; }

    /// <summary>
    /// For debugging: extra Linux kernel command-line arguments, one per item, added after the library's own. For
    /// example <c>loglevel=7</c> shows the kernel's boot messages in <see cref="VmFailedException.ConsoleTail"/>.
    /// </summary>
    public IReadOnlyList<string> KernelArguments { get; init; } = [];

    /// <summary>For MicroVM.Debug: another way for the image to reach the guest. null = an EROFS disk.</summary>
    internal PrepareRootfs? PrepareRootfs { get; init; }

    /// <summary>CONFIG_NR_CPUS of our kernels. A guest with more CPUs starts, but silently leaves out the rest.</summary>
    internal static int MaxCpus(bool arm64) => arm64 ? 512 : 64;

    /// <summary>
    /// Checks the values that need no host or image; every start calls it first, before any download. Host-dependent
    /// checks happen in NetworkPlan and SharePlan.
    /// </summary>
    internal void Validate()
    {
        ValidateMachine();
        ValidateMainProcess();
        Network?.Validate();
        if (Shares is null)
            throw new ArgumentNullException(nameof(Shares));
        if (HostCommands is null)
            throw new ArgumentNullException(nameof(HostCommands));
        HashSet<string> guestPaths = new(StringComparer.Ordinal);
        for (int i = 0; i < Shares.Count; i++)
        {
            Share share = Shares[i]
                ?? throw new ArgumentException($"Shares[{i}] is null.", nameof(Shares));
            string guestPath = Share.NormalizeGuestPath(share.GuestPath, i);
            if (!guestPaths.Add(guestPath))
                throw new ArgumentException(
                    $"Shares[{i}]: guest path {guestPath} is used by more than one share.",
                    nameof(Shares)
                );
            // A share at /run would get a folder for the commands in the caller's own folder, or fail if it is read-only.
            if (HostCommands.Count > 0 && Overlap(guestPath, Agent.AgentProtocol.HostCommandFolder))
                throw new ArgumentException(
                    $"Shares[{i}]: guest path {guestPath} can't be used with host commands, which need {Agent.AgentProtocol.HostCommandFolder}.",
                    nameof(Shares)
                );
        }
        ExecRequests.Validate(this);
    }

    /// <summary>One of the two folders is the other one or inside it.</summary>
    private static bool Overlap(string a, string b) =>
        (a + "/").StartsWith(b + "/", StringComparison.Ordinal)
        || (b + "/").StartsWith(a + "/", StringComparison.Ordinal);

    /// <summary>What can be known without the image, whose Entrypoint may come before <see cref="Command"/>.</summary>
    private void ValidateMainProcess()
    {
        if (!StartMainProcess && (Command is not null || Entrypoint is not null))
            throw new ArgumentException(
                "StartMainProcess is false, so there can't be a Command or an Entrypoint.",
                nameof(StartMainProcess)
            );
        if (Entrypoint is [null or "", ..])
            throw new ArgumentException(
                "Entrypoint's first element can't be empty. An empty list removes the image's entrypoint.",
                nameof(Entrypoint)
            );
        if (Entrypoint is [] && Command is null or [] or [null or "", ..])
            throw new ArgumentException(
                "Without an entrypoint, Command must have at least one element, and the first can't be empty.",
                nameof(Command)
            );
    }

    private void ValidateMachine()
    {
        if (!Enum.IsDefined(Pull))
            throw new ArgumentException($"Unknown pull policy {Pull}.");
        if (Image is null)
            throw new ArgumentNullException(nameof(Image), "An image is required.");
        RegistryCredentials?.Validate();
        if (Cpus < 1)
            throw new ArgumentOutOfRangeException(
                nameof(Cpus),
                Cpus,
                "At least one CPU is needed."
            );
        int maxCpus = MaxCpus(RuntimeAssets.IsArm64);
        if (Cpus > maxCpus)
            throw new ArgumentOutOfRangeException(
                nameof(Cpus),
                Cpus,
                $"The guest's kernel can use at most {maxCpus} CPUs."
            );
        if (MemoryMb < MinMemoryMb)
            throw new ArgumentOutOfRangeException(
                nameof(MemoryMb),
                MemoryMb,
                $"At least {MinMemoryMb} MB of memory is needed."
            );
        if (StartTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(StartTimeout),
                StartTimeout,
                "StartTimeout must be positive."
            );
        if (KernelArguments is null)
            throw new ArgumentNullException(nameof(KernelArguments));
        // The kernel splits its command line on spaces, so an argument with whitespace in it would become several.
        foreach (string arg in KernelArguments)
            if (
                string.IsNullOrEmpty(arg) || arg.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            )
                throw new ArgumentException(
                    $"Kernel argument '{arg}' is empty or has whitespace in it. Give one argument per item, such as \"loglevel=7\".",
                    nameof(KernelArguments)
                );
    }
}

/// <summary>Like <c>docker run --pull</c>.</summary>
public enum PullPolicy
{
    /// <summary>Use the image the tag pointed to when it was last looked up, however old, without asking the registry. Pull it only if it isn't cached.</summary>
    IfMissing,

    /// <summary>Look the tag up on every start, and download the image only if it changed. Uses the cached image when the registry can't be reached.</summary>
    Always,
}

/// <summary>
/// An image in a registry or an archive. The registry in a name decides which servers this process contacts, so check
/// names that come from users against the registries you allow.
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

public sealed record NetworkOptions
{
    public IList<PortForward> Ports { get; init; } = [];

    /// <summary>
    /// What the guest can reach. The default, <see cref="NetworkAccess.Public"/>, is the internet but not the LAN or
    /// this host. Whatever the setting, forwarded ports answer anyone who connects to them.
    /// </summary>
    public NetworkAccess Access { get; init; } = NetworkAccess.Public;

    /// <summary>
    /// Exceptions to <see cref="Access"/>: the first rule that matches a destination decides, and <see cref="Access"/>
    /// does if none match.
    /// </summary>
    public IList<NetworkRule> Rules { get; init; } = [];

    /// <summary>The guest's IPv4 subnet. The guest is <c>.2</c>; the gateway, which also answers DNS, is <c>.1</c>.</summary>
    public string Cidr { get; init; } = "192.168.127.0/24";

    /// <summary>
    /// Checks everything that needs no host: the subnet, the rules, each port, and that no host port (other than 0) or
    /// guest port is forwarded twice. Picking free ports for host port 0 is left to NetworkPlan.
    /// </summary>
    internal void Validate()
    {
        _ = VmNetwork.ParseSubnet(Cidr ?? "");
        if (!Enum.IsDefined(Access))
            throw new ArgumentException($"Unknown network access {Access}.");
        if (Rules is null)
            throw new ArgumentNullException(nameof(Rules));
        foreach (NetworkRule? rule in Rules)
        {
            if (rule is null)
                throw new ArgumentException("Network.Rules contains a null entry.");
            if (
                rule.IsAllow
                && Access != NetworkAccess.Full
                && rule.Destination.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6
            )
                throw new ArgumentException(
                    $"The network rule '{rule}' needs Access = Full: with {Access} the guest has no IPv6."
                );
        }
        if (Ports is null)
            throw new ArgumentNullException(nameof(Ports));
        HashSet<(PortProtocol, IPAddress, int)> hostPorts = [];
        HashSet<(PortProtocol, int)> guestPorts = [];
        foreach (PortForward? p in Ports)
        {
            if (p is null)
                throw new ArgumentException("Network.Ports contains a null entry.");
            if (p.GuestPort is < 1 or > 65535)
                throw new ArgumentException($"Guest port {p.GuestPort} is not from 1 to 65535.");
            if (p.HostPort is < 0 or > 65535)
                throw new ArgumentException($"Host port {p.HostPort} is not from 0 to 65535.");
            if (p.HostAddress is null)
                throw new ArgumentException(
                    $"Port forward {p.HostPort} -> {p.GuestPort} has no HostAddress."
                );
            if (!Enum.IsDefined(p.Protocol))
                throw new ArgumentException(
                    $"Unknown protocol {p.Protocol} for port {p.HostPort}."
                );
            // OpenVMM would accept it, but drop every connection when this computer has no routable IPv6 address.
            if (p.HostAddress.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException(
                    $"Host port {p.DescribeHost()} can't be forwarded: IPv6 host addresses aren't supported. Use an IPv4 one: 127.0.0.1 for this computer only, or 0.0.0.0 for others too."
                );
            if (p.HostPort != 0 && !hostPorts.Add((p.Protocol, p.HostAddress, p.HostPort)))
                throw new ArgumentException(
                    $"Host port {p.DescribeHost()} is forwarded more than once."
                );
            if (!guestPorts.Add((p.Protocol, p.GuestPort)))
                throw new ArgumentException(
                    $"Guest port {p.GuestPort}/{p.ProtocolName} is forwarded more than once; OpenVMM allows one forward per guest port."
                );
        }
    }
}

/// <summary>
/// What a guest can connect to. The host enforces it, so it holds even against root in the guest. A refused TCP
/// connection fails at once; anything but <see cref="Full"/> also refuses IPv6, since the LAN's IPv6 addresses look
/// like the internet's. <c>169.254.0.0/16</c> is always refused unless a <see cref="NetworkRule"/> opens it, because on
/// a cloud machine <c>169.254.169.254</c> gives out the machine's credentials.
/// </summary>
public enum NetworkAccess
{
    /// <summary>Nothing, DNS included. Forwarded ports still work.</summary>
    None,

    /// <summary>
    /// This host and the LAN, but not the internet. In the guest, <c>host.vm.internal</c> leads to the host's
    /// <c>127.0.0.1</c>, for example <c>host.vm.internal:5432</c>.
    /// </summary>
    Local,

    /// <summary>The internet: public IPv4 addresses that aren't this host's. Not the LAN or this host.</summary>
    Public,

    /// <summary>Everything: the internet, the LAN, this host (<c>host.vm.internal</c>, as with Local) and IPv6.</summary>
    Full,
}

/// <summary>
/// Allows or denies connections from the guest to an address or range, in <see cref="NetworkOptions.Rules"/>. The host
/// enforces it, as with <see cref="NetworkAccess"/>. Replies to connections the guest accepted are never blocked.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>An allow rule wider than <c>169.254.0.0/16</c> leaves that range closed; allow it, or an address in it, by
/// name.</item>
/// <item>Rules don't apply to <c>host.vm.internal</c> or to DNS through the gateway. <see cref="NetworkOptions.Access"/>
/// decides about those.</item>
/// </list>
/// </remarks>
public sealed record NetworkRule
{
    private NetworkRule(bool isAllow, string destination, int? port, PortProtocol? protocol)
    {
        IsAllow = isAllow;
        Destination = ParseDestination(destination);
        if (port is < 1 or > 65535)
            throw new ArgumentException($"Port {port} is not from 1 to 65535.", nameof(port));
        Port = port;
        if (protocol is PortProtocol p && !Enum.IsDefined(p))
            throw new ArgumentException($"Unknown protocol {protocol}.", nameof(protocol));
        Protocol = protocol;
    }

    /// <summary>Whether the rule allows connections or denies them.</summary>
    public bool IsAllow { get; }
    public IPNetwork Destination { get; }

    /// <summary>null = any port.</summary>
    public int? Port { get; }

    /// <summary>null = TCP and UDP, and ping if <see cref="Port"/> is null too.</summary>
    public PortProtocol? Protocol { get; }

    /// <param name="destination">An address (<c>10.0.0.5</c>) or a range (<c>10.0.0.0/8</c>), IPv4 or IPv6.</param>
    /// <param name="port">null = any port.</param>
    /// <param name="protocol">null = TCP and UDP, and ping if <paramref name="port"/> is null too.</param>
    /// <exception cref="ArgumentException">The destination, port or protocol isn't valid.</exception>
    public static NetworkRule Allow(
        string destination,
        int? port = null,
        PortProtocol? protocol = null
    ) => new(true, destination, port, protocol);

    /// <inheritdoc cref="Allow"/>
    public static NetworkRule Deny(
        string destination,
        int? port = null,
        PortProtocol? protocol = null
    ) => new(false, destination, port, protocol);

    /// <summary>Such as <c>allow tcp 10.0.0.0/8 port 5432</c>.</summary>
    public override string ToString()
    {
        string protocol = Protocol switch
        {
            null => "",
            PortProtocol.Udp => "udp ",
            _ => "tcp ",
        };
        string port = Port is null ? "" : $" port {Port}";
        return $"{(IsAllow ? "allow" : "deny")} {protocol}{Destination}{port}";
    }

    private static IPNetwork ParseDestination(string destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int slash = destination.IndexOf('/', StringComparison.Ordinal);
        string given = slash < 0 ? destination : destination[..slash];
        // IPAddress also reads short and octal forms ("10.1" is 10.0.0.1), which here are likely typos.
        if (
            !IPAddress.TryParse(given, out IPAddress? address)
            || (
                address.AddressFamily == AddressFamily.InterNetwork
                && !given.Equals(address.ToString(), StringComparison.Ordinal)
            )
            || address is { AddressFamily: AddressFamily.InterNetworkV6, ScopeId: not 0 }
        )
            throw Invalid(
                "is not an IP address or a range such as 10.0.0.0/8. Names aren't supported"
            );
        if (address.IsIPv4MappedToIPv6)
            throw Invalid(
                $"is an IPv4 address in IPv6 form; write it as IPv4, such as {address.MapToIPv4()}"
            );

        IPNetwork network;
        if (slash < 0)
            network = new(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
        else if (!IPNetwork.TryParse(destination, out network))
            throw Invalid("has no valid prefix length after the slash");
        if (!address.Equals(network.BaseAddress))
            throw Invalid($"has host bits set; the range is {network}");
        if (slash < 0 && (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)))
            throw Invalid($"is a single address; for every address, use {address}/0");
        if (IPAddress.IsLoopback(address))
            throw Invalid(
                "is the guest itself. For the host's loopback, set Access to Local or Full and connect to host.vm.internal"
            );
        return network;

        ArgumentException Invalid(string why) =>
            new($"Network rule destination '{destination}' {why}.", nameof(destination));
    }
}

public enum PortProtocol
{
    Tcp,
    Udp,
}

/// <summary>Host port 0 picks a free port. Read the result from <see cref="LinuxVm.Ports"/>.</summary>
public sealed record PortForward(int HostPort, int GuestPort)
{
    public PortProtocol Protocol { get; init; } = PortProtocol.Tcp;

    /// <summary>The address of this computer to listen on. IPv4 only.</summary>
    public IPAddress HostAddress { get; init; } = IPAddress.Loopback;

    internal string ProtocolName => Protocol == PortProtocol.Udp ? "udp" : "tcp";

    /// <summary>For messages: <c>127.0.0.1:8080/tcp</c>, <c>[::1]:8080/tcp</c>.</summary>
    internal string DescribeHost() => $"{new IPEndPoint(HostAddress, HostPort)}/{ProtocolName}";
}

/// <summary>
/// Functions of this app that programs in the guest can run as commands. Each has a name and returns text, which becomes
/// the command's output, or an exit code, or nothing:
/// <code>
/// HostCommands =
/// {
///     { "get-secret", "Prints a secret. Usage: get-secret NAME", async (call, ct) => await vault.ReadAsync(call.Arguments[0], ct) },
///     { "notify", async (call, ct) => { await ui.ShowAsync(call.Arguments[0], ct); } },
/// }
/// </code>
/// A description is what the command prints for <c>--help</c>, so a person or an AI agent can find out how to use it.
/// <para>
/// Every process in the guest can run every command, so check the arguments as you would those of a web request. Up to 64
/// run at a time in one VM, on several threads; more wait. They can already run before <c>LinuxVm.StartAsync</c>
/// returns, and are cancelled when the guest's program ends or the VM stops.
/// </para>
/// <para>
/// In the guest they are in <c>/run/host/bin</c>, first on the <c>PATH</c>. Use the full path where a login shell or sudo
/// sets another <c>PATH</c>.
/// </para>
/// </summary>
public sealed class HostCommandCollection : IReadOnlyCollection<HostCommand>
{
    private const int MaxNameLength = 64;
    private readonly List<HostCommand> _commands = [];

    public int Count => _commands.Count;

    /// <summary>The text that <paramref name="handler"/> returns is the output, as it is; the exit code is 0.</summary>
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task<string>> handler) =>
        AddText(name, null, handler);

    /// <inheritdoc cref="Add(string, Func{IHostCommandCall, CancellationToken, Task{string}})"/>
    public void Add(
        string name,
        string description,
        Func<IHostCommandCall, CancellationToken, Task<string>> handler
    ) => AddText(name, Checked(description), handler);

    /// <summary><paramref name="handler"/> returns the exit code, from 0 to 255; anything else becomes 255.</summary>
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task<int>> handler) =>
        AddExitCode(name, null, handler);

    /// <inheritdoc cref="Add(string, Func{IHostCommandCall, CancellationToken, Task{int}})"/>
    public void Add(
        string name,
        string description,
        Func<IHostCommandCall, CancellationToken, Task<int>> handler
    ) => AddExitCode(name, Checked(description), handler);

    /// <summary>The exit code is 0 once <paramref name="handler"/> is done.</summary>
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task> handler) =>
        AddAction(name, null, handler);

    /// <inheritdoc cref="Add(string, Func{IHostCommandCall, CancellationToken, Task})"/>
    public void Add(
        string name,
        string description,
        Func<IHostCommandCall, CancellationToken, Task> handler
    ) => AddAction(name, Checked(description), handler);

    public IEnumerator<HostCommand> GetEnumerator() => _commands.GetEnumerator();

    private static string Checked(string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        return description;
    }

    private void AddText(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<string>> handler
    )
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(name, description, async (call, ct) =>
            (0, await handler(call, ct).ConfigureAwait(false) ?? "")
        );
    }

    private void AddExitCode(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<int>> handler
    )
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(name, description, async (call, ct) =>
            (await handler(call, ct).ConfigureAwait(false), "")
        );
    }

    private void AddAction(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task> handler
    )
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(name, description, async (call, ct) =>
        {
            await handler(call, ct).ConfigureAwait(false);
            return (0, "");
        });
    }

    private void Add(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<(int ExitCode, string Output)>> handler
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (
            name.Length > MaxNameLength
            || !(char.IsAsciiLetterOrDigit(name[0]) || name[0] == '_')
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        )
            throw new ArgumentException(
                $"'{name}' can't be the name of a host command. Use up to {MaxNameLength} letters, digits, '-', '_' and '.', and start with a letter, a digit or '_'.",
                nameof(name)
            );
        if (_commands.Any(c => c.Name == name))
            throw new ArgumentException($"There is already a host command '{name}'.", nameof(name));
        _commands.Add(new HostCommand(name, description, handler));
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() =>
        GetEnumerator();
}

/// <summary>An entry of a <see cref="HostCommandCollection"/>.</summary>
public sealed class HostCommand
{
    internal HostCommand(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<(int ExitCode, string Output)>> handler
    )
    {
        Name = name;
        Description = description;
        Handler = handler;
    }

    public string Name { get; }

    /// <summary>What <c>--help</c> prints. null = <c>--help</c> is an argument like any other.</summary>
    public string? Description { get; }

    internal Func<
        IHostCommandCall,
        CancellationToken,
        Task<(int ExitCode, string Output)>
    > Handler { get; }
}

/// <summary>
/// A host command that a program in the guest runs. Everything in it comes from the guest, so don't trust it. Later
/// versions may add members.
/// </summary>
public interface IHostCommandCall
{
    string Name { get; }

    /// <summary>Without the name.</summary>
    IReadOnlyList<string> Arguments { get; }

    /// <summary>Where the command was run: a path in the guest.</summary>
    string WorkingDirectory { get; }

    /// <summary>
    /// What is piped to the command. It stays with the script that runs the command until you read here.
    /// </summary>
    Stream StandardInput { get; }

    /// <summary>Each write reaches the guest at once. Returned text comes after it.</summary>
    Stream StandardOutput { get; }

    Stream StandardError { get; }

    /// <summary>
    /// All of <see cref="StandardInput"/> as UTF-8 text. Above 16 MiB it throws a <see cref="HostCommandException"/>;
    /// read the stream for more.
    /// </summary>
    Task<string> ReadInputAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Throw it from a host command to make it fail with this message, which the guest sees on standard error. Any other
/// exception gives exit code 1 and says nothing about itself in the guest: its details go to
/// <see cref="System.Diagnostics.Trace"/>.
/// </summary>
public sealed class HostCommandException(string message, int exitCode = 1) : Exception(message)
{
    /// <summary>From 1 to 255.</summary>
    public int ExitCode { get; } =
        exitCode is >= 1 and <= 255
            ? exitCode
            : throw new ArgumentOutOfRangeException(
                nameof(exitCode),
                exitCode,
                "A failed command's exit code is from 1 to 255."
            );
}

/// <summary>
/// A host folder shared with the guest (virtio-fs). <paramref name="HostPath"/> may be relative or long; on Windows,
/// network and device paths are not supported. <paramref name="GuestPath"/> is absolute; missing folders are created.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The guest acts on the files as the host user who started the VM. Linux permissions are not enforced
/// against the host: guest root, or any guest user, can change anything that user can.</item>
/// <item>Symlinks made in the guest resolve in the guest. A junction or symlink on the host that points out of
/// the folder is not followed by the guest.</item>
/// <item>File-change notifications don't cross into the guest, so file watchers there must poll.</item>
/// <item>Linux and macOS hosts: modes and owners are the host files' own, as with <c>docker run -v</c>. Host
/// programs do follow symlinks the guest creates, so don't let them trust links in a folder the guest writes
/// to.</item>
/// <item>macOS: new files take the folder's group. APFS is case-insensitive by default, and treats the composed
/// and decomposed forms of a name as one. On FAT32 or exFAT, creating a symlink fails with "Operation not
/// permitted".</item>
/// <item>Windows, NTFS: guest <c>chmod</c> and <c>chown</c> are stored as extended attributes on your files.</item>
/// <item>Windows, FAT32 or exFAT: there is nowhere to store them, so every file shows as mode 777 owned by root,
/// <c>chmod</c> and <c>chown</c> succeed without effect, and creating a symlink fails with "Operation not
/// permitted".</item>
/// <item>Windows: NTFS is case-insensitive by default, so two names that differ only in case are the same
/// file.</item>
/// <item>Windows: names it doesn't allow (such as <c>a:b</c> or <c>x?</c>) work in the guest; on the host the
/// reserved characters appear as private-use characters, as with WSL.</item>
/// <item>Windows: programs there can't follow symlinks made in the guest.</item>
/// <item>Windows: a file another program has open without sharing gives "Permission denied" in the guest.</item>
/// </list>
/// </remarks>
public sealed record Share(string HostPath, string GuestPath)
{
    /// <summary>Enforced by the host as well as the guest mount: guest root can't write even after remounting.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// An absolute Linux path without empty or "." parts. ".." is rejected, not resolved, so the mount point is what
    /// the caller wrote; so is "/". <paramref name="index"/> names the share in messages.
    /// </summary>
    internal static string NormalizeGuestPath(string? path, int index)
    {
        ArgumentException Bad(string why) =>
            new($"Shares[{index}]: guest path '{path}' {why}", nameof(LinuxVmOptions.Shares));

        if (string.IsNullOrEmpty(path))
            throw Bad("is empty.");
        if (path[0] != '/')
            throw Bad("must be absolute (start with /).");
        if (path.Contains('\0', StringComparison.Ordinal))
            throw Bad("contains a NUL character.");
        string[] parts =
        [
            .. path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."),
        ];
        if (parts.Contains(".."))
            throw Bad("must not contain '..'.");
        if (parts.Length == 0)
            throw Bad("can't be /: a share can't replace the image's root.");
        return "/" + string.Join('/', parts);
    }
}

/// <summary>
/// How a command runs. What is not set comes from the VM's options, then from the image. The same options can be used for
/// any number of commands.
/// </summary>
public sealed record ExecOptions
{
    public IDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>();
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }

    /// <summary>
    /// Runs the process under a pseudo-terminal of this size, like <c>docker exec -t</c>: programs see a terminal,
    /// so shells prompt, editors draw and Ctrl+C (byte 0x03 on standard input) interrupts. The terminal's output,
    /// both streams, comes on <see cref="IVmProcess.StandardOutput"/>; <see cref="IVmProcess.StandardError"/> stays
    /// empty. Closing standard input sends Ctrl+D. TERM is xterm-256color unless the environment sets it.
    /// </summary>
    public TerminalSize? Terminal { get; init; }
}

/// <summary>A terminal's size in character cells, each from 1 to 65535.</summary>
public readonly record struct TerminalSize(int Columns, int Rows);

/// <summary>For <c>WriteFileAsync</c>. What is null stays as it is on a file that exists.</summary>
public sealed record GuestFileOptions
{
    /// <summary>
    /// The file's owner, in the forms of <see cref="ExecOptions.User"/>: <c>name</c>, <c>uid</c>, <c>name:group</c> or
    /// <c>uid:gid</c>. null = root for a new file.
    /// </summary>
    public string? Owner { get; init; }

    /// <summary>null = 644 for a new file. For a script, add the execute bits.</summary>
    public UnixFileMode? Mode { get; init; }
}

public sealed record ExecResult(int ExitCode, string StandardOutput, string StandardError);

public enum VmState
{
    Running,
    Stopped,
    Crashed,
}

/// <summary>
/// The steps of a start, in order. One that has nothing to do is left out: an image that was used before needs no
/// download and no new disk.
/// </summary>
public enum VmStartStage
{
    /// <summary>Checking the host, and finding out what the image consists of.</summary>
    ResolvingImage,

    /// <summary>Downloading the layers that aren't cached. Those that are in are unpacked meanwhile.</summary>
    DownloadingImage,

    /// <summary>Unpacking the layers and making a disk of them, which later starts use again.</summary>
    PreparingDisk,

    /// <summary>From creating the VM until its kernel, network and shares are up.</summary>
    Booting,

    /// <summary>Left out when there is none.</summary>
    StartingMainProcess,

    /// <summary>The last report: the VM is up and its main process has started. It may not be ready for requests yet.</summary>
    Running,
}

/// <summary>How far a start is. For a <see cref="VmStartProgressHandler"/>.</summary>
public sealed record VmStartProgress
{
    internal VmStartProgress() { }

    public VmStartStage Stage { get; internal init; }

    /// <summary>
    /// From 0 to 100, of this stage and not of the whole start. Only for <see cref="VmStartStage.DownloadingImage"/> and
    /// <see cref="VmStartStage.PreparingDisk"/>; null for the others, which can't be measured.
    /// </summary>
    public int? Percent { get; internal init; }

    /// <summary>What has arrived of <see cref="DownloadBytes"/>. null except while downloading.</summary>
    public long? DownloadedBytes { get; internal init; }

    /// <summary>The size of the layers to download, without those in the cache. null except while downloading.</summary>
    public long? DownloadBytes { get; internal init; }
}

/// <summary>
/// Gets a report when a start enters a stage, and for each whole percent of one that can be measured. Stages and
/// percentages only go up. The calls come one at a time and in order, on any thread, and none after the start has ended.
/// The start waits for each call, so return quickly, and don't use an <c>async</c> lambda: nothing would wait for it. An
/// exception ends the start and is what it throws. An <see cref="IProgress{T}"/> can be passed as
/// <c>progress.Report</c>. Create a <see cref="Progress{T}"/> on the UI thread: created elsewhere, it passes reports on
/// through the thread pool, in any order and even after the start.
/// </summary>
public delegate void VmStartProgressHandler(VmStartProgress progress);

/// <summary>From <see cref="LinuxVm.GetCapabilities"/>.</summary>
public sealed record HostCapabilities
{
    internal HostCapabilities() { }

    public bool CanRun { get; internal init; }

    /// <summary>Why VMs can't run here, and how to fix it. null when they can.</summary>
    public string? Reason { get; internal init; }

    /// <summary>Whether <see cref="LinuxVmOptions.NestedVirtualization"/> works here.</summary>
    public bool NestedVirtualization { get; internal init; }
}

/// <summary>
/// A running VM, from <c>LinuxVm.StartAsync</c>. Code that takes this interface can be tested without a VM. Later
/// versions may add members to it.
/// </summary>
public interface ILinuxVm : IAsyncDisposable
{
    VmState State { get; }
    IReadOnlyList<PortForward> Ports { get; }

    /// <summary>The image's own process. null when <see cref="LinuxVmOptions.StartMainProcess"/> was false.</summary>
    IVmProcess? MainProcess { get; }

    /// <summary>Runs a command to its end, with no input. Any exit code is a result, not an exception.</summary>
    /// <exception cref="ProcessStartException">The command could not be started.</exception>
    Task<ExecResult> ExecAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Starts a command, and returns once it runs.</summary>
    /// <exception cref="ProcessStartException">The command could not be started.</exception>
    Task<IVmProcess> StartProcessAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs a command connected to this app's console, like <c>docker exec -it</c>: the guest gets a terminal the
    /// size of the console window and follows its resizes, and every key, Ctrl+C included, goes to the guest.
    /// Returns the exit code once the command exits. When the console is redirected, standard input, output and
    /// error are piped instead, with a terminal only if <see cref="ExecOptions.Terminal"/> is set.
    /// </summary>
    /// <exception cref="ProcessStartException">The command could not be started.</exception>
    Task<int> RunInteractiveAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Connects to a TCP server in the guest, on its <c>127.0.0.1</c> or, if nothing listens there, its <c>::1</c>. It
    /// needs no forwarded port and no network device, and reaches servers that listen only on the guest's loopback.
    /// </summary>
    /// <exception cref="SocketException">
    /// The connection failed, with <see cref="SocketError.ConnectionRefused"/> when nothing listens on the port yet.
    /// </exception>
    Task<VmConnection> ConnectAsync(int guestPort, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a file in the guest, as root, up to 2 GB. It works in images without a shell. Symlinks are followed.
    /// </summary>
    /// <param name="guestPath">An absolute path, also one in a share.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The guest may not read the file.</exception>
    /// <exception cref="LinuxVmException">The file can't be read for another reason.</exception>
    Task<byte[]> ReadFileAsync(string guestPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same for a file of any size, into <paramref name="destination"/>. After a failure, it can hold a part of the
    /// file.
    /// </summary>
    /// <inheritdoc cref="ReadFileAsync(string, CancellationToken)"/>
    Task ReadFileAsync(
        string guestPath,
        Stream destination,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes a file in the guest, as root, and creates missing folders. A file that exists is overwritten in place, and
    /// keeps its owner and mode unless <paramref name="options"/> sets them. Symlinks are followed. After a failure or a
    /// cancellation, the file can hold a part of the content.
    /// </summary>
    /// <param name="guestPath">An absolute path, also one in a share.</param>
    /// <param name="content">All of the file's content.</param>
    /// <param name="options">null = a new file is root's, with mode 644.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="UnauthorizedAccessException">The guest may not write the file.</exception>
    /// <exception cref="LinuxVmException">The file can't be written for another reason.</exception>
    Task WriteFileAsync(
        string guestPath,
        ReadOnlyMemory<byte> content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>The same for content of any size: a stream, read from its current position to its end.</summary>
    /// <inheritdoc cref="WriteFileAsync(string, ReadOnlyMemory{byte}, GuestFileOptions?, CancellationToken)"/>
    Task WriteFileAsync(
        string guestPath,
        Stream content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Sends SIGTERM to every process in the guest, waits up to <paramref name="gracePeriod"/> (null = 10 seconds), kills
    /// what is left and powers off. Disposing the VM does the same with 2 seconds.
    /// </summary>
    Task StopAsync(TimeSpan? gracePeriod = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// A process in the guest. Read StandardOutput and StandardError at the same time: each holds up to 1 MiB unread, and
/// once one is full the process waits, on both. The main process never waits: what doesn't fit is discarded. Disposing it
/// kills the process if it still runs.
/// </summary>
public interface IVmProcess : IAsyncDisposable
{
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }

    /// <summary>Sends a Linux signal, such as 15 for SIGTERM, to the process and its group.</summary>
    Task SignalAsync(int signal, CancellationToken cancellationToken = default);

    /// <summary>Resizes the process's terminal; it gets SIGWINCH. Only for a process started with a terminal.</summary>
    Task ResizeTerminalAsync(TerminalSize size, CancellationToken cancellationToken = default);

    /// <summary>Returns the exit code: 128 + n for a process that signal n killed.</summary>
    Task<int> WaitForExitAsync(CancellationToken cancellationToken = default);
}

/// <summary>Messages can quote the guest, an image or a registry, so they go through <see cref="GuestText.Clean"/>.</summary>
public class LinuxVmException(string message, Exception? inner = null)
    : Exception(GuestText.Clean(message), inner);

/// <summary>Hypervisor missing, disabled or not permitted. The message says how to fix it.</summary>
public sealed class HostNotSupportedException(string message) : LinuxVmException(message);

public sealed class ImageException(string message, Exception? inner = null)
    : LinuxVmException(message, inner);

/// <summary>
/// A command could not be started, such as one that doesn't exist. The message says why. Once a command runs, its exit
/// code is a result, whatever it is.
/// </summary>
public sealed class ProcessStartException(string message, int exitCode) : LinuxVmException(message)
{
    /// <summary>
    /// What a shell or <c>docker run</c> would exit with: 127 if the command or its interpreter doesn't exist, 126 if it
    /// can't be executed, 125 if its user, working directory or terminal could not be set up.
    /// </summary>
    public int ExitCode { get; } = exitCode;
}

/// <summary>The VM didn't start or stopped unexpectedly. Carries the last console output.</summary>
public sealed class VmFailedException(string message, string consoleTail)
    : LinuxVmException(message)
{
    /// <summary>The guest's own text, unchanged. To print or log it, use <see cref="CleanConsoleTail"/>.</summary>
    public string ConsoleTail { get; } = consoleTail;

    /// <summary><see cref="ConsoleTail"/> without escape sequences and control characters.</summary>
    public string CleanConsoleTail => GuestText.Clean(ConsoleTail);
}
