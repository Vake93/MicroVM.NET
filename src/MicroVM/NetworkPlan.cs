using System.Net;
using System.Net.Sockets;

namespace MicroVM;

/// <summary>Turns the public <see cref="NetworkOptions"/> into a <see cref="VmNetwork"/> with concrete host ports.</summary>
internal static class NetworkPlan
{
    /// <summary>Validates the options and picks a free port for each host port 0. null options = no network device.</summary>
    public static VmNetwork? Create(NetworkOptions? options)
    {
        if (options is null)
            return null;
        ArgumentNullException.ThrowIfNull(options.Ports, nameof(NetworkOptions.Ports));
        IPNetwork subnet = VmNetwork.ParseSubnet(options.Cidr ?? "");

        VmPortForward[] ports = new VmPortForward[options.Ports.Count];
        HashSet<(VmProtocol, IPAddress, int)> picked = [];
        for (int i = 0; i < ports.Length; i++)
        {
            PortForward p = options.Ports[i];
            if (p is null)
                throw new ArgumentException("Network.Ports contains a null entry.");
            if (p.guest is < 1 or > 65535)
                throw new ArgumentException($"Guest port {p.guest} is not from 1 to 65535.");
            if (p.host is < 0 or > 65535)
                throw new ArgumentException($"Host port {p.host} is not from 0 to 65535.");
            if (p.HostAddress is null)
                throw new ArgumentException(
                    $"Port forward {p.host} -> {p.guest} has no HostAddress."
                );
            if (
                p.HostAddress.AddressFamily
                is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            )
                throw new ArgumentException($"Host address {p.HostAddress} is not IPv4 or IPv6.");
            if (!Enum.IsDefined(p.Protocol))
                throw new ArgumentException($"Unknown protocol {p.Protocol} for port {p.host}.");

            VmProtocol protocol = p.Protocol == PortProtocol.Udp ? VmProtocol.Udp : VmProtocol.Tcp;
            int hostPort = p.host;
            while (
                hostPort == 0 || (p.host == 0 && !picked.Add((protocol, p.HostAddress, hostPort)))
            )
                hostPort = FreePort(protocol, p.HostAddress);
            ports[i] = new VmPortForward(protocol, p.HostAddress, hostPort, p.guest);
        }
        foreach (
            IGrouping<
                (VmProtocol Protocol, IPAddress HostAddress, int HostPort),
                VmPortForward
            > dup in ports
                .GroupBy(p => (p.Protocol, p.HostAddress, p.HostPort))
                .Where(g => g.Count() > 1)
        )
            throw new ArgumentException(
                $"Host port {Describe(dup.First())} is forwarded more than once."
            );
        foreach (
            IGrouping<
                (VmProtocol Protocol, int GuestPort, AddressFamily AddressFamily),
                VmPortForward
            > dup in ports
                .GroupBy(p => (p.Protocol, p.GuestPort, p.HostAddress.AddressFamily))
                .Where(g => g.Count() > 1)
        )
            throw new ArgumentException(
                $"Guest port {dup.Key.GuestPort}/{Name(dup.Key.Protocol)} is forwarded more than once; OpenVMM allows one forward per guest port and address family."
            );

        return new VmNetwork
        {
            Subnet = subnet,
            Ports = ports,
            AllowHostAccess = options.AllowHostAccess,
        };
    }

    /// <summary>The first forwarded port that can't be bound now, or null if all of them can.</summary>
    public static VmPortForward? FindUnavailablePort(VmNetwork network)
    {
        foreach (VmPortForward p in network.Ports)
        {
            try
            {
                using Socket s = NewSocket(p.Protocol, p.HostAddress);
                s.Bind(new IPEndPoint(p.HostAddress, p.HostPort));
            }
            catch (SocketException)
            {
                return p;
            }
        }
        return null;
    }

    /// <summary>
    /// Asks the OS for a free port, then releases it for OpenVMM to bind. Another process can take it in between;
    /// the caller retries then (SPEC section 9).
    /// </summary>
    static int FreePort(VmProtocol protocol, IPAddress address)
    {
        using Socket s = NewSocket(protocol, address);
        s.Bind(new IPEndPoint(address, 0));
        return (
            (IPEndPoint)(
                s.LocalEndPoint
                ?? throw new InvalidOperationException("The probe socket has no local endpoint.")
            )
        ).Port;
    }

    static Socket NewSocket(VmProtocol protocol, IPAddress address)
    {
        Socket s =
            protocol == VmProtocol.Udp
                ? new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
                : new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        // Default options, like OpenVMM's own sockets (socket2), so a probe fails when OpenVMM's bind would.
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            s.DualMode = false;
        return s;
    }

    public static string Describe(VmPortForward p) =>
        p.HostAddress.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{p.HostAddress}]:{p.HostPort}/{Name(p.Protocol)}"
            : $"{p.HostAddress}:{p.HostPort}/{Name(p.Protocol)}";

    static string Name(VmProtocol p) => p == VmProtocol.Udp ? "udp" : "tcp";
}
