using MicroVM.Agent;
using MicroVM.Hosting;
using Vmservice;

namespace MicroVM.OpenVmm;

/// <summary>Turns a <see cref="VmSpec"/> into OpenVMM's configuration.</summary>
internal static class OpenVmmConfig
{
    /// <summary>Socket names in the VM's private directory.</summary>
    public const string ManagementSocket = "m.sock",
        ConsoleSocket = "c.sock",
        VsockSocket = HostPlatformCommon.VsockSocket;

    /// <param name="directory">The VM's private directory, for its serial and vsock sockets.</param>
    /// <param name="nicId">How ModifyResource names the network device later.</param>
    public static VMConfig Build(VmSpec spec, IHostPlatform host, string directory, string nicId)
    {
        PcieRootComplex rc = BuildRootComplex(spec, host, directory, nicId);
        return new VMConfig
        {
            DirectBoot = new DirectBoot
            {
                KernelPath = spec.KernelPath,
                InitrdPath = spec.InitrdPath,
                KernelCmdline = spec.KernelCmdline,
            },
            MemoryConfig = new MemoryConfig { MemoryMb = (ulong)spec.MemoryMb },
            ProcessorConfig = new ProcessorConfig { ProcessorCount = (uint)spec.Cpus },
            NestedVirt = spec.NestedVirtualization,
            SerialConfig = new SerialConfig
            {
                Ports =
                {
                    new SerialConfig.Types.Config
                    {
                        Port = 0,
                        SocketPath = Path.Combine(directory, ConsoleSocket),
                    },
                },
            },
            // The defaults for reset and watchdog restart the guest, which turns a panic into a boot loop.
            GuestPowerActions = new VMConfig.Types.GuestPowerActions
            {
                Shutdown = VMConfig.Types.GuestPowerAction.Halt,
                Reset = VMConfig.Types.GuestPowerAction.Halt,
                Crash = VMConfig.Types.GuestPowerAction.Halt,
                Watchdog = VMConfig.Types.GuestPowerAction.Halt,
            },
            DisableVmbus = true,
            Pcie = new PcieTopologyConfig { RootComplexes = { rc } },
        };
    }

    /// <summary>One root port per device. The guest sees the order of the ports.</summary>
    private static PcieRootComplex BuildRootComplex(
        VmSpec spec,
        IHostPlatform host,
        string directory,
        string nicId
    )
    {
        PcieRootComplex rc = new()
        {
            Name = "rc0",
            StartBus = 0,
            LowMmio = 64UL << 20,
            HighMmio = 1UL << 30,
        };
        rc.RootPorts.Add(
            Port(
                "vsock",
                new VirtioDevice
                {
                    Vsock = new VirtioVsock { SocketPath = Path.Combine(directory, VsockSocket) },
                }
            )
        );
        rc.RootPorts.Add(Port("rng", new VirtioDevice { Rng = new VirtioRng() }));
        if (spec.RootDiskPath is { } disk)
            rc.RootPorts.Add(Port("blk", ImageDiskDevice(disk)));
        if (spec.TempDiskPath is { } tempDisk)
            rc.RootPorts.Add(Port("tmp", TempDiskDevice(tempDisk)));
        if (spec.Network is { } network)
            rc.RootPorts.Add(Port("net", new VirtioDevice { Net = BuildNic(network, nicId) }));
        // One virtio-fs device per share (SPEC section 10).
        for (int i = 0; i < spec.Shares.Count; i++)
            rc.RootPorts.Add(Port($"fs{i}", ShareDevice(spec.Shares[i], host)));

        // One bus behind each root port, and bus 0. The guest kernel probes every declared bus, and each probe leaves
        // the VM.
        rc.EndBus = (uint)rc.RootPorts.Count;
        return rc;
    }

    /// <summary>
    /// read_only makes OpenVMM open the file read-only and refuse guest writes, so VMs can share one cached image.
    /// </summary>
    private static VirtioDevice ImageDiskDevice(string path) =>
        new()
        {
            Blk = new VirtioBlk
            {
                Backend = new DiskBackend { File = new FileDisk { Path = path } },
                ReadOnly = true,
                Serial = AgentProtocol.RootDiskSerial,
            },
        };

    private static VirtioDevice TempDiskDevice(string path) =>
        new()
        {
            Blk = new VirtioBlk
            {
                Backend = new DiskBackend { File = new FileDisk { Path = path } },
                Serial = AgentProtocol.TempDiskSerial,
            },
        };

    /// <summary>"ro" makes OpenVMM refuse writes itself, so a guest remounting read-write still can't change anything.</summary>
    private static VirtioDevice ShareDevice(VmShare share, IHostPlatform host) =>
        new()
        {
            Fs = new VirtioFs
            {
                Tag = share.Tag,
                RootPath = host.GetShareRootForVmm(share.HostPath),
                MountOptions = host.GetShareMountOptions(share.HostPath, share.ReadOnly),
            },
        };

    /// <summary>virtio-net with consomme, OpenVMM's user-mode NAT. Addresses are explicit (SPEC section 9).</summary>
    private static VirtioNet BuildNic(VmNetwork network, string nicId)
    {
        ConsommeBackend consomme = new()
        {
            Cidr = network.Subnet.ToString(),
            ClientIp = network.GuestAddress.ToString(),
            GatewayIp = network.Gateway.ToString(),
            NetMask = network.NetMask.ToString(),
            InternalDns = network.Dns is not null,
            AllowHostLocalAccess = network.AllowHostAccess,
            Egress = network.Egress switch
            {
                VmEgress.All => ConsommeEgress.EgressAll,
                VmEgress.Internet => ConsommeEgress.EgressInternet,
                VmEgress.Local => ConsommeEgress.EgressLocal,
                VmEgress.None => ConsommeEgress.EgressNone,
                _ => throw new ArgumentOutOfRangeException(nameof(network)),
            },
        };
        foreach (VmPortForward p in network.Ports)
            consomme.Ports.Add(
                new PortConfig
                {
                    HostPort = (uint)p.HostPort,
                    GuestPort = (uint)p.GuestPort,
                    Protocol = ToProto(p.Protocol),
                    // Always explicit: an empty address binds every interface (SPEC D11).
                    HostAddress = p.HostAddress.ToString(),
                }
            );
        foreach (VmEgressRule r in network.Rules)
        {
            ConsommeEgressRule rule = new()
            {
                Allow = r.Allow,
                Cidr = r.Destination.ToString(),
                Port = (uint)(r.Port ?? 0), // 0 = any
            };
            if (r.Protocol is VmProtocol protocol)
                rule.Protocol = ToProto(protocol); // unset = any
            consomme.EgressRules.Add(rule);
        }
        return new VirtioNet
        {
            MacAddress = "02-00-00-00-00-01", // locally administered; each VM has its own NAT
            // Lets ModifyResource reach this NIC (our OpenVMM patch 0001).
            NicId = nicId,
            Backend = new NicBackend { Consomme = consomme },
        };
    }

    private static IpProtocol ToProto(VmProtocol protocol) =>
        protocol == VmProtocol.Udp ? IpProtocol.Udp : IpProtocol.Tcp;

    private static PciePort Port(string name, VirtioDevice device) =>
        new()
        {
            Name = name,
            Attached = new PcieAttachment { Device = new PcieDeviceKind { Virtio = device } },
        };
}
