using System.Net;
using System.Net.Sockets;

namespace MicroVM;

/// <summary>Turns the public <see cref="NetworkOptions"/> into a <see cref="VmNetwork"/> with concrete host ports.</summary>
internal static class NetworkPlan
{
    /// <summary>
    /// Picks a free port for each host port 0. The options must have passed <see cref="NetworkOptions.Validate"/>.
    /// null options = no network device. Tests replace <see cref="FreePort"/>.
    /// </summary>
    /// <exception cref="LinuxVmException">This computer doesn't have a forward's host address.</exception>
    public static VmNetwork? Create(
        NetworkOptions? options,
        Func<VmProtocol, IPAddress, int>? findFreePort = null
    )
    {
        findFreePort ??= FreePort;
        if (options is null)
            return null;
        IPNetwork subnet = VmNetwork.ParseSubnet(options.Cidr);

        // The ports given explicitly are taken: a picked port must not land on one of them.
        HashSet<(VmProtocol, IPAddress, int)> taken =
        [
            .. options
                .Ports.Where(p => p.Host != 0)
                .Select(p => (ToVm(p.Protocol), p.HostAddress, p.Host)),
        ];
        VmPortForward[] ports = new VmPortForward[options.Ports.Count];
        for (int i = 0; i < ports.Length; i++)
        {
            PortForward p = options.Ports[i];
            VmProtocol protocol = ToVm(p.Protocol);
            int hostPort = p.Host;
            while (hostPort == 0)
            {
                int free;
                try
                {
                    free = findFreePort(protocol, p.HostAddress);
                }
                catch (SocketException e)
                {
                    throw CannotForward(new(protocol, p.HostAddress, 0, p.Guest), e, e);
                }
                if (taken.Add((protocol, p.HostAddress, free)))
                    hostPort = free;
            }
            ports[i] = new VmPortForward(protocol, p.HostAddress, hostPort, p.Guest);
        }

        return new VmNetwork
        {
            Subnet = subnet,
            Ports = ports,
            AllowHostAccess = options.Access is NetworkAccess.Local or NetworkAccess.Full,
            Egress = options.Access switch
            {
                NetworkAccess.None => VmEgress.None,
                NetworkAccess.Local => VmEgress.Local,
                NetworkAccess.Public => VmEgress.Internet,
                NetworkAccess.Full => VmEgress.All,
                _ => throw new ArgumentException($"Unknown network access {options.Access}."),
            },
            Rules =
            [
                .. options.Rules.Select(r => new VmEgressRule(
                    r.IsAllow,
                    r.Destination,
                    r.Protocol is PortProtocol p ? ToVm(p) : null,
                    r.Port
                )),
            ],
        };
    }

    /// <summary>The error for a forward whose host port can't be bound, for the reason the bind gave.</summary>
    public static LinuxVmException CannotForward(
        VmPortForward port,
        SocketException reason,
        Exception inner
    )
    {
        string problem = reason.SocketErrorCode switch
        {
            SocketError.AddressNotAvailable =>
                $"can't be used, because this computer doesn't have the address {port.HostAddress}",
            SocketError.AccessDenied when !OperatingSystem.IsWindows() =>
                "isn't allowed for this user (ports below 1024 usually need root)",
            SocketError.AddressAlreadyInUse when !OperatingSystem.IsWindows() =>
                "is already in use",
            SocketError.AddressAlreadyInUse or SocketError.AccessDenied =>
                "is already in use, or reserved by Windows",
            _ => $"can't be used ({reason.Message})",
        };
        return new LinuxVmException(
            $"Host port {Describe(port)} {problem}, so it can't be forwarded to guest port {port.GuestPort}.",
            inner
        );
    }

    /// <summary>A forward whose host port can't be bound, and why.</summary>
    public sealed record Unavailable(VmPortForward Port, SocketException Reason);

    /// <summary>The first forwarded port that can't be bound now, or null if all of them can.</summary>
    public static Unavailable? FindUnavailablePort(VmNetwork network)
    {
        foreach (VmPortForward p in network.Ports)
        {
            try
            {
                using Socket s = NewSocket(p.Protocol, p.HostAddress);
                s.Bind(new IPEndPoint(p.HostAddress, p.HostPort));
            }
            catch (SocketException e)
            {
                return new Unavailable(p, e);
            }
        }
        return null;
    }

    /// <summary>
    /// Asks the OS for a free port, then releases it for OpenVMM to bind. Another process can take it in between;
    /// the caller retries then (SPEC section 9).
    /// </summary>
    internal static int FreePort(VmProtocol protocol, IPAddress address)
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

    private static Socket NewSocket(VmProtocol protocol, IPAddress address)
    {
        // The same options as OpenVMM's own sockets, so a probe fails only when OpenVMM's bind would. OpenVMM sets
        // SO_REUSEADDR for TCP on Linux alone (patch 0010). On Unix, .NET sets it when binding a socket created as Tcp;
        // Unspecified gives the same socket without it.
        Socket s =
            protocol == VmProtocol.Udp
                ? new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
                : new Socket(
                    address.AddressFamily,
                    SocketType.Stream,
                    OperatingSystem.IsMacOS() ? ProtocolType.Unspecified : ProtocolType.Tcp
                );
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            s.DualMode = false;
        return s;
    }

    private static VmProtocol ToVm(PortProtocol p) =>
        p == PortProtocol.Udp ? VmProtocol.Udp : VmProtocol.Tcp;

    /// <summary>A planned forward as the public type, with the host port actually forwarded.</summary>
    public static PortForward ToPublic(VmPortForward p) =>
        new(p.HostPort, p.GuestPort)
        {
            Protocol = p.Protocol == VmProtocol.Udp ? PortProtocol.Udp : PortProtocol.Tcp,
            HostAddress = p.HostAddress,
        };

    /// <summary>For messages: <c>127.0.0.1:8080/tcp</c>, <c>[::1]:8080/tcp</c>.</summary>
    public static string Describe(VmPortForward p) => ToPublic(p).DescribeHost();
}
