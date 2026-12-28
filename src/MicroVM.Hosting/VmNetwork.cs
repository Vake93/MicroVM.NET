using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace MicroVM.Hosting;

/// <summary>
/// A NAT network for one VM: the guest's subnet, forwarded ports and host access. Nothing VMM-specific.
/// The guest is <c>.2</c> and the gateway <c>.1</c> of the subnet; the gateway also answers DNS (SPEC section 9).
/// </summary>
internal sealed record VmNetwork
{
    public required IPNetwork Subnet { get; init; }

    /// <summary>Forwarded ports, each with a concrete host port (never 0).</summary>
    public IReadOnlyList<VmPortForward> Ports { get; init; } = [];

    /// <summary>Let the guest reach the host's loopback and unspecified addresses.</summary>
    public bool AllowHostAccess { get; init; }

    /// <summary>Where the guest may start connections.</summary>
    public VmEgress Egress { get; init; }

    /// <summary>Exceptions to <see cref="Egress"/>; the first match decides.</summary>
    public IReadOnlyList<VmEgressRule> Rules { get; init; } = [];

    public IPAddress Gateway => Host(1);
    public IPAddress GuestAddress => Host(2);

    /// <summary>null with no egress: queries go to the host's resolver, so names could carry data out.</summary>
    public IPAddress? Dns => Egress == VmEgress.None ? null : Gateway;

    public IPAddress NetMask
    {
        get
        {
            uint mask = Subnet.PrefixLength == 0 ? 0u : uint.MaxValue << (32 - Subnet.PrefixLength);
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, mask);
            return new IPAddress(bytes);
        }
    }

    private IPAddress Host(uint n)
    {
        byte[] bytes = Subnet.BaseAddress.GetAddressBytes();
        BinaryPrimitives.WriteUInt32BigEndian(
            bytes,
            BinaryPrimitives.ReadUInt32BigEndian(bytes) + n
        );
        return new IPAddress(bytes);
    }

    /// <summary>Parses the caller's CIDR: IPv4, room for at least a gateway, the guest and a broadcast address.</summary>
    public static IPNetwork ParseSubnet(string cidr)
    {
        if (
            !IPNetwork.TryParse(cidr, out IPNetwork subnet)
            || subnet.BaseAddress.AddressFamily != AddressFamily.InterNetwork
        )
            throw new ArgumentException(
                $"Network Cidr '{cidr}' is not an IPv4 network such as 192.168.127.0/24."
            );
        // IPNetwork.TryParse clears host bits silently; a typo there would move the guest to another subnet.
        IPAddress given = IPAddress.Parse(
            cidr.AsSpan(0, cidr.IndexOf('/', StringComparison.Ordinal))
        );
        if (!given.Equals(subnet.BaseAddress))
            throw new ArgumentException(
                $"Network Cidr '{cidr}' has host bits set; the network is {subnet}."
            );
        if (subnet.PrefixLength is < 8 or > 29)
            throw new ArgumentException(
                $"Network Cidr '{cidr}' must have a prefix length from /8 to /29."
            );
        return subnet;
    }
}

/// <summary>Where a guest may start connections (our OpenVMM patch 0003).</summary>
internal enum VmEgress
{
    /// <summary>Anywhere the host can reach.</summary>
    All,

    /// <summary>Public IPv4 addresses that aren't the host's.</summary>
    Internet,

    /// <summary>The host's addresses and non-public IPv4 (the LAN).</summary>
    Local,

    /// <summary>Nowhere.</summary>
    None,
}

/// <summary>
/// Allows or refuses a range of destinations (our OpenVMM patch 0007); null = any protocol or port. Link-local IPv4 is
/// refused without a rule of /16 or narrower that allows it.
/// </summary>
internal sealed record VmEgressRule(
    bool Allow,
    IPNetwork Destination,
    VmProtocol? Protocol,
    int? Port
);

internal enum VmProtocol
{
    Tcp,
    Udp,
}

internal sealed record VmPortForward(
    VmProtocol Protocol,
    IPAddress HostAddress,
    int HostPort,
    int GuestPort
);
