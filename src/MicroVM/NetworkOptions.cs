using System.Net;
using System.Net.Sockets;

namespace MicroVM;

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
