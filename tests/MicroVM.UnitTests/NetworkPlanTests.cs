using System.Net.Sockets;

namespace MicroVM.UnitTests;

public class NetworkPlanTests
{
    private static readonly IHostPlatform s_host = HostPlatforms.Current;

    private static VmNetwork? Plan(
        NetworkOptions? options,
        Func<VmProtocol, IPAddress, int>? findFreePort = null
    ) => NetworkPlan.Create(options, s_host, findFreePort);

    [Fact]
    public void NullNetworkMeansNoDevice() => Assert.Null(Plan(null));

    [Fact]
    public void DefaultNetworkUsesTheSpecSubnet()
    {
        VmNetwork n = Require.NotNull(Plan(new NetworkOptions()));
        Assert.Equal("192.168.127.0/24", n.Subnet.ToString());
        Assert.Equal(IPAddress.Parse("192.168.127.1"), n.Gateway);
        Assert.Equal(IPAddress.Parse("192.168.127.2"), n.GuestAddress);
        Assert.Equal(n.Gateway, n.Dns);
        Assert.Equal(IPAddress.Parse("255.255.255.0"), n.NetMask);
        Assert.Empty(n.Ports);
        Assert.False(n.AllowHostAccess);
        Assert.Equal(VmEgress.Internet, n.Egress);
    }

    [Theory]
    [InlineData(NetworkAccess.None, false, "None")]
    [InlineData(NetworkAccess.Local, true, "Local")]
    [InlineData(NetworkAccess.Public, false, "Internet")]
    [InlineData(NetworkAccess.Full, true, "All")]
    public void AccessSetsHostAccessAndEgress(NetworkAccess access, bool host, string egress)
    {
        VmNetwork n = Require.NotNull(Plan(new NetworkOptions { Access = access }));
        Assert.Equal(host, n.AllowHostAccess);
        Assert.Equal(egress, n.Egress.ToString());
        // Names resolved through the host would be a way out of a VM with no access.
        Assert.Equal(access == NetworkAccess.None, n.Dns is null);
    }

    [Fact]
    public void UnknownAccessIsRejected()
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            new NetworkOptions { Access = (NetworkAccess)42 }.Validate()
        );
        Assert.Contains("network access", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RulesKeepTheirOrderAndSettings()
    {
        NetworkOptions options = new()
        {
            Access = NetworkAccess.Full,
            Rules =
            {
                NetworkRule.Deny("192.168.1.50"),
                NetworkRule.Allow("192.168.1.0/24", port: 5432),
                NetworkRule.Allow("0.0.0.0/0", 53, PortProtocol.Udp),
                NetworkRule.Deny("2001:db8::/32", protocol: PortProtocol.Tcp),
            },
        };
        options.Validate();
        VmNetwork n = Require.NotNull(Plan(options));
        Assert.Equal(
            [
                new VmEgressRule(false, IPNetwork.Parse("192.168.1.50/32"), null, null),
                new VmEgressRule(true, IPNetwork.Parse("192.168.1.0/24"), null, 5432),
                new VmEgressRule(true, IPNetwork.Parse("0.0.0.0/0"), VmProtocol.Udp, 53),
                new VmEgressRule(false, IPNetwork.Parse("2001:db8::/32"), VmProtocol.Tcp, null),
            ],
            n.Rules
        );
        Assert.Equal(
            [
                "deny 192.168.1.50/32",
                "allow 192.168.1.0/24 port 5432",
                "allow udp 0.0.0.0/0 port 53",
                "deny tcp 2001:db8::/32",
            ],
            options.Rules.Select(r => r.ToString())
        );
    }

    [Theory]
    [InlineData("", "not an IP address")]
    [InlineData("example.com", "Names aren't supported")]
    [InlineData("10.1", "not an IP address")] // .NET reads it as 10.0.0.1
    [InlineData("010.0.0.1", "not an IP address")] // and this as octal
    [InlineData("fe80::1%3", "not an IP address")]
    [InlineData("10.0.0.0/33", "prefix length")]
    [InlineData("10.0.0.0/", "prefix length")]
    [InlineData("10.0.0.5/8", "the range is 10.0.0.0/8")]
    [InlineData("::ffff:10.0.0.1", "write it as IPv4, such as 10.0.0.1")]
    [InlineData("0.0.0.0", "use 0.0.0.0/0")]
    [InlineData("127.0.0.1", "host.vm.internal")]
    [InlineData("::1", "host.vm.internal")]
    public void BadRuleDestinationsAreRejected(string destination, string reason)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() => NetworkRule.Deny(destination));
        Assert.Contains(reason, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BadRulePortsAndProtocolsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => NetworkRule.Allow("10.0.0.1", port: 0));
        Assert.Throws<ArgumentException>(() => NetworkRule.Allow("10.0.0.1", port: 65536));
        Assert.Throws<ArgumentException>(() =>
            NetworkRule.Allow("10.0.0.1", protocol: (PortProtocol)7)
        );
    }

    [Fact]
    public void AllowingIpv6NeedsFull()
    {
        NetworkOptions With(NetworkAccess access, NetworkRule rule) =>
            new() { Access = access, Rules = { rule } };

        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            With(NetworkAccess.Public, NetworkRule.Allow("2001:db8::1")).Validate()
        );
        Assert.Contains("Access = Full", e.Message, StringComparison.Ordinal);
        With(NetworkAccess.Full, NetworkRule.Allow("2001:db8::1")).Validate();
        With(NetworkAccess.Public, NetworkRule.Deny("2001:db8::1")).Validate();
    }

    [Fact]
    public void OtherSubnetsDeriveTheirAddresses()
    {
        VmNetwork n = Require.NotNull(Plan(new NetworkOptions { Cidr = "10.20.0.0/16" }));
        Assert.Equal(IPAddress.Parse("10.20.0.1"), n.Gateway);
        Assert.Equal(IPAddress.Parse("10.20.0.2"), n.GuestAddress);
        Assert.Equal(IPAddress.Parse("255.255.0.0"), n.NetMask);
    }

    [Theory]
    [InlineData("nonsense", "not an IPv4 network")]
    [InlineData("192.168.127.5/24", "host bits set")]
    [InlineData("fd00::/64", "not an IPv4 network")]
    [InlineData("10.0.0.0/30", "from /8 to /29")]
    [InlineData("10.0.0.0/7", "from /8 to /29")]
    [InlineData("", "not an IPv4 network")]
    public void BadCidrsAreRejected(string cidr, string reason)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            new NetworkOptions { Cidr = cidr }.Validate()
        );
        Assert.Contains("Cidr", e.Message, StringComparison.Ordinal);
        Assert.Contains(reason, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PortsKeepTheirSettingsAndOrder()
    {
        VmNetwork n = Require.NotNull(
            Plan(
                new NetworkOptions
                {
                    Ports =
                    {
                        new(8080, 80),
                        new(5353, 53) { Protocol = PortProtocol.Udp },
                        new(9000, 9000) { HostAddress = IPAddress.Any },
                    },
                }
            )
        );
        Assert.Equal(
            [
                new VmPortForward(VmProtocol.Tcp, IPAddress.Loopback, 8080, 80),
                new VmPortForward(VmProtocol.Udp, IPAddress.Loopback, 5353, 53),
                new VmPortForward(VmProtocol.Tcp, IPAddress.Any, 9000, 9000),
            ],
            n.Ports
        );
    }

    [Fact]
    public void HostPortZeroPicksDistinctFreePorts()
    {
        VmNetwork n = Require.NotNull(
            Plan(
                new NetworkOptions
                {
                    Ports =
                    {
                        new(0, 80),
                        new(0, 81),
                        new(0, 53) { Protocol = PortProtocol.Udp },
                    },
                }
            )
        );
        Assert.All(n.Ports, p => Assert.InRange(p.HostPort, 1, 65535));
        Assert.Equal(
            2,
            n.Ports.Where(p => p.Protocol == VmProtocol.Tcp)
                .Select(p => p.HostPort)
                .Distinct()
                .Count()
        );
        Assert.Null(NetworkPlan.FindUnavailablePort(n, s_host));
    }

    [Theory]
    [InlineData(0, 0)] // host 0 is valid; the guest port is the bad one
    [InlineData(-1, 80)]
    [InlineData(70000, 80)]
    [InlineData(8080, 0)]
    [InlineData(8080, 65536)]
    public void OutOfRangePortsAreRejected(int host, int guest)
    {
        Assert.Throws<ArgumentException>(() =>
            new NetworkOptions { Ports = { new(host, guest) } }.Validate()
        );
    }

    [Theory]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void Ipv6HostAddressesAreRejected(string address)
    {
        PortForward port = new(8080, 80) { HostAddress = IPAddress.Parse(address) };
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            new NetworkOptions { Ports = { port } }.Validate()
        );
        Assert.Contains($"[{address}]:8080/tcp", e.Message, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateForwardsAreRejected()
    {
        ArgumentException host = Assert.Throws<ArgumentException>(() =>
            new NetworkOptions { Ports = { new(8080, 80), new(8080, 81) } }.Validate()
        );
        Assert.Contains("127.0.0.1:8080/tcp", host.Message, StringComparison.Ordinal);

        // consomme keeps one listener per guest port.
        ArgumentException guest = Assert.Throws<ArgumentException>(() =>
            new NetworkOptions { Ports = { new(8080, 80), new(8081, 80) } }.Validate()
        );
        Assert.Contains("Guest port 80/tcp", guest.Message, StringComparison.Ordinal);

        // The same port over TCP and UDP is fine, and so are several host ports 0.
        NetworkOptions ok = new()
        {
            Ports =
            {
                new(5300, 53),
                new(5300, 53) { Protocol = PortProtocol.Udp },
                new(0, 80),
                new(0, 81),
            },
        };
        ok.Validate();
        Assert.NotNull(Plan(ok));
    }

    [Fact]
    public void NullPortEntryIsRejected()
    {
        // A caller ignoring nullable annotations.
        NetworkOptions options = new()
        {
            Ports = (IList<PortForward>)Array.CreateInstance(typeof(PortForward), 1),
        };
        ArgumentException e = Assert.Throws<ArgumentException>(() => options.Validate());
        Assert.Contains("null entry", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APickedPortIsNeverAnExplicitOne()
    {
        // The OS offers the explicit port first, then the same port for both picks.
        Queue<int> offered = new([8080, 9001, 9001, 9002]);
        VmNetwork n = Require.NotNull(
            Plan(new NetworkOptions { Ports = { new(0, 81), new(8080, 80), new(0, 82) } }, (_, _) =>
                offered.Dequeue()
            )
        );
        Assert.Equal([9001, 8080, 9002], n.Ports.Select(p => p.HostPort));
    }

    /// <summary>With no other port free, the OS offers the same one each time.</summary>
    [Fact]
    public void PickingAPortGivesUpWhenOnlyUsedOnesAreOffered()
    {
        int offers = 0;
        LinuxVmException e = Assert.Throws<LinuxVmException>(() =>
            Plan(new NetworkOptions { Ports = { new(8080, 80), new(0, 81) } }, (_, _) =>
            {
                offers++;
                return 8080;
            })
        );
        Assert.Contains("guest port 81/tcp", e.Message, StringComparison.Ordinal);
        Assert.Equal(NetworkPlan.FreePortTries, offers);
    }

    /// <summary>192.0.2.1 is reserved for documentation, so no computer has it.</summary>
    [Fact]
    public void AHostAddressThisComputerDoesNotHaveIsNamed()
    {
        static NetworkOptions Forward(int hostPort) =>
            new() { Ports = { new(hostPort, 80) { HostAddress = IPAddress.Parse("192.0.2.1") } } };

        LinuxVmException picked = Assert.Throws<LinuxVmException>(() => Plan(Forward(0)));
        VmNetwork n = Require.NotNull(Plan(Forward(8080)));
        NetworkPlan.Unavailable port = Require.NotNull(NetworkPlan.FindUnavailablePort(n, s_host));
        LinuxVmException given = NetworkPlan.CannotForward(
            port.Port,
            s_host,
            port.Reason,
            port.Reason
        );

        Assert.All([picked, given], e =>
        {
            Assert.Contains("doesn't have the address 192.0.2.1", e.Message);
            Assert.DoesNotContain("in use", e.Message);
        });
        Assert.Contains("192.0.2.1:8080/tcp", given.Message, StringComparison.Ordinal);
    }

    /// <summary>Windows refuses its reserved ports, the others those below 1024 to a user without the right to them.</summary>
    [Fact]
    public void APortThatIsRefusedIsExplained()
    {
        SocketException refused = new((int)SocketError.AccessDenied);
        string message = NetworkPlan
            .CannotForward(
                new(VmProtocol.Tcp, IPAddress.Loopback, 80, 80),
                s_host,
                refused,
                refused
            )
            .Message;
        Assert.Contains(
            OperatingSystem.IsWindows() ? "reserved by Windows" : "ports below 1024",
            message,
            StringComparison.Ordinal
        );
    }

    /// <summary>
    /// OpenVMM can bind a port whose last connection is in TIME_WAIT on Linux (patch 0010), but not on macOS. The
    /// check must agree, or a failed start blames the wrong port.
    /// </summary>
    [Fact]
    public async Task APortInTimeWaitIsUnavailableOnlyOnMacOS()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Windows lets the port be bound again.");
        CancellationToken ct = TestContext.Current.CancellationToken;
        int port;
        using (TcpListener listener = new(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using TcpClient client = new();
            await client.ConnectAsync(IPAddress.Loopback, port, ct);
            using (Socket accepted = await listener.AcceptSocketAsync(ct))
                accepted.Shutdown(SocketShutdown.Both); // the side that closes first keeps the port
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], ct));
        }
        VmNetwork n = Require.NotNull(Plan(new NetworkOptions { Ports = { new(port, 80) } }));
        NetworkPlan.Unavailable? unavailable = NetworkPlan.FindUnavailablePort(n, s_host);
        if (OperatingSystem.IsMacOS())
            Assert.Equal(port, Require.NotNull(unavailable).Port.HostPort);
        else
            Assert.Null(unavailable);
    }

    [Fact]
    public void FindUnavailablePortNamesAPortInUse()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int busy = ((IPEndPoint)listener.LocalEndpoint).Port;
        VmNetwork n = Require.NotNull(
            Plan(new NetworkOptions { Ports = { new(0, 80), new(busy, 81) } })
        );
        NetworkPlan.Unavailable taken = Require.NotNull(NetworkPlan.FindUnavailablePort(n, s_host));
        Assert.Equal(busy, taken.Port.HostPort);
        Assert.Equal($"127.0.0.1:{busy}/tcp", NetworkPlan.Describe(taken.Port));
        Assert.Contains(
            "already in use",
            NetworkPlan.CannotForward(taken.Port, s_host, taken.Reason, taken.Reason).Message,
            StringComparison.Ordinal
        );
    }
}
