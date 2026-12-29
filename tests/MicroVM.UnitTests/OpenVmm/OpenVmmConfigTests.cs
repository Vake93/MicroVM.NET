using MicroVM.Agent;
using MicroVM.OpenVmm;
using Vmservice;

namespace MicroVM.UnitTests.OpenVmm;

/// <summary>Settings for openvmm that a VM would also run without, so no VM test notices when one is lost.</summary>
public class OpenVmmConfigTests
{
    private static readonly VmSpec s_spec = new()
    {
        KernelPath = "kernel",
        InitrdPath = "initrd",
        KernelCmdline = "quiet",
    };

    private static List<VirtioDevice> Devices(VmSpec spec) =>
        [
            .. OpenVmmConfig
                .Build(spec, HostPlatforms.Current, "folder", "nic")
                .Pcie.RootComplexes.Single()
                .RootPorts.Select(p => p.Attached.Device.Virtio),
        ];

    private static ConsommeBackend Nat(VmNetwork network) =>
        Devices(s_spec with { Network = network })
            .Single(d => d.Net is not null)
            .Net.Backend.Consomme;

    /// <summary>VMs share the cached image, so guest root must not be able to change it.</summary>
    [Fact]
    public void OnlyTheTemporaryDiskCanBeWritten()
    {
        List<VirtioDevice> devices = Devices(
            s_spec with
            {
                RootDiskPath = "image",
                TempDiskPath = "temp",
            }
        );
        Assert.Equal(
            [
                ("image", AgentProtocol.RootDiskSerial, true),
                ("temp", AgentProtocol.TempDiskSerial, false),
            ],
            devices
                .Where(d => d.Blk is not null)
                .Select(d => (d.Blk.Backend.File.Path, d.Blk.Serial, d.Blk.ReadOnly))
        );
    }

    /// <summary>To openvmm, no protocol and port 0 mean any: a setting that got lost would open more than the rule says.</summary>
    [Fact]
    public void RulesKeepTheirOrderProtocolAndPort()
    {
        ConsommeBackend nat = Nat(
            new()
            {
                Subnet = IPNetwork.Parse("192.168.127.0/24"),
                Rules =
                [
                    new(true, IPNetwork.Parse("1.1.1.1/32"), VmProtocol.Udp, 53),
                    new(false, IPNetwork.Parse("1.1.1.0/24"), VmProtocol.Tcp, null),
                    new(true, IPNetwork.Parse("0.0.0.0/0"), null, 443),
                ],
            }
        );
        Assert.Equal(
            [
                (true, "1.1.1.1/32", IpProtocol.Udp, 53u),
                (false, "1.1.1.0/24", IpProtocol.Tcp, 0u),
                (true, "0.0.0.0/0", null, 443u),
            ],
            nat.EgressRules.Select(r =>
                (r.Allow, r.Cidr, r.HasProtocol ? r.Protocol : (IpProtocol?)null, r.Port)
            )
        );
    }

    /// <summary>VM tests forward from 127.0.0.1 only: other addresses could raise a firewall prompt.</summary>
    [Fact]
    public void ForwardsListenOnTheAddressTheyName()
    {
        ConsommeBackend nat = Nat(
            new()
            {
                Subnet = IPNetwork.Parse("192.168.127.0/24"),
                Ports =
                [
                    new(VmProtocol.Tcp, IPAddress.Any, 8080, 80),
                    new(VmProtocol.Udp, IPAddress.Loopback, 5353, 53),
                ],
            }
        );
        Assert.Equal(
            [("0.0.0.0", 8080u, 80u, IpProtocol.Tcp), ("127.0.0.1", 5353u, 53u, IpProtocol.Udp)],
            nat.Ports.Select(p => (p.HostAddress, p.HostPort, p.GuestPort, p.Protocol))
        );
    }
}
