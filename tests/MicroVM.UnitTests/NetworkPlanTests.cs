using System.Net.Sockets;

namespace MicroVM.UnitTests;

public class NetworkPlanTests
{
    [Fact]
    public void NullNetworkMeansNoDevice() => Assert.Null(NetworkPlan.Create(null));

    [Fact]
    public void DefaultNetworkUsesTheSpecSubnet()
    {
        VmNetwork n = Require.NotNull(NetworkPlan.Create(new NetworkOptions()));
        Assert.Equal("192.168.127.0/24", n.Subnet.ToString());
        Assert.Equal(IPAddress.Parse("192.168.127.1"), n.Gateway);
        Assert.Equal(IPAddress.Parse("192.168.127.2"), n.GuestAddress);
        Assert.Equal(n.Gateway, n.Dns);
        Assert.Equal(IPAddress.Parse("255.255.255.0"), n.NetMask);
        Assert.Empty(n.Ports);
        Assert.False(n.AllowHostAccess);
    }

    [Fact]
    public void OtherSubnetsDeriveTheirAddresses()
    {
        VmNetwork n = Require.NotNull(
            NetworkPlan.Create(new NetworkOptions { Cidr = "10.20.0.0/16" })
        );
        Assert.Equal(IPAddress.Parse("10.20.0.1"), n.Gateway);
        Assert.Equal(IPAddress.Parse("10.20.0.2"), n.GuestAddress);
        Assert.Equal(IPAddress.Parse("255.255.0.0"), n.NetMask);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("192.168.127.5/24")] // host bits set
    [InlineData("fd00::/64")]
    [InlineData("10.0.0.0/30")]
    [InlineData("10.0.0.0/4")]
    [InlineData("")]
    public void BadCidrsAreRejected(string cidr)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            NetworkPlan.Create(new NetworkOptions { Cidr = cidr })
        );
        Assert.Contains("Cidr", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PortsKeepTheirSettingsAndOrder()
    {
        VmNetwork n = Require.NotNull(
            NetworkPlan.Create(
                new NetworkOptions
                {
                    Ports =
                    {
                        new(8080, 80),
                        new(5353, 53) { Protocol = PortProtocol.Udp },
                        new(9000, 9000) { HostAddress = IPAddress.Any },
                    },
                    AllowHostAccess = true,
                }
            )
        );
        Assert.True(n.AllowHostAccess);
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
            NetworkPlan.Create(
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
        Assert.Null(NetworkPlan.FindUnavailablePort(n));
    }

    [Theory]
    [InlineData(0, 80)]
    [InlineData(-1, 80)]
    [InlineData(70000, 80)]
    [InlineData(8080, 0)]
    [InlineData(8080, 65536)]
    public void OutOfRangePortsAreRejected(int host, int guest)
    {
        if (host == 0)
            guest = 0; // host 0 is valid; make the guest port the bad one
        Assert.Throws<ArgumentException>(() =>
            NetworkPlan.Create(new NetworkOptions { Ports = { new(host, guest) } })
        );
    }

    [Fact]
    public void DuplicateForwardsAreRejected()
    {
        ArgumentException host = Assert.Throws<ArgumentException>(() =>
            NetworkPlan.Create(new NetworkOptions { Ports = { new(8080, 80), new(8080, 81) } })
        );
        Assert.Contains("127.0.0.1:8080/tcp", host.Message, StringComparison.Ordinal);

        // consomme keeps one listener per guest port and address family.
        ArgumentException guest = Assert.Throws<ArgumentException>(() =>
            NetworkPlan.Create(new NetworkOptions { Ports = { new(8080, 80), new(8081, 80) } })
        );
        Assert.Contains("Guest port 80/tcp", guest.Message, StringComparison.Ordinal);

        // The same port over TCP and UDP is fine.
        Assert.NotNull(
            NetworkPlan.Create(
                new NetworkOptions
                {
                    Ports =
                    {
                        new(5300, 53),
                        new(5300, 53) { Protocol = PortProtocol.Udp },
                    },
                }
            )
        );
    }

    [Fact]
    public void FindUnavailablePortNamesAPortInUse()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int busy = ((IPEndPoint)listener.LocalEndpoint).Port;
        VmNetwork n = Require.NotNull(
            NetworkPlan.Create(new NetworkOptions { Ports = { new(0, 80), new(busy, 81) } })
        );
        VmPortForward taken = Require.NotNull(NetworkPlan.FindUnavailablePort(n));
        Assert.Equal(busy, taken.HostPort);
        Assert.Equal($"127.0.0.1:{busy}/tcp", NetworkPlan.Describe(taken));
    }
}
