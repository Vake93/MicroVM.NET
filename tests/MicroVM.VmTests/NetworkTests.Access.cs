using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MicroVM.VmTests;

/// <summary>What each NetworkAccess level and the rules let the guest reach.</summary>
public partial class NetworkTests
{
    // The guest's side of the NAT.
    private const string Gateway = "192.168.127.1";
    private const string MappedLoopback = "192.168.127.254";

    /// <summary>Clouds serve a machine's credentials here; GitHub's runners are cloud machines.</summary>
    private static readonly IPEndPoint CloudMetadata = new(IPAddress.Parse("169.254.169.254"), 80);
    private static readonly IPEndPoint PublicWeb = new(IPAddress.Parse("1.1.1.1"), 80);
    private static readonly IPEndPoint PublicHttps = new(IPAddress.Parse("1.1.1.1"), 443);

    /// <summary>One service at two addresses: with one denied, the other shows it's the rule that refuses.</summary>
    private static readonly IPEndPoint GoogleDns = new(IPAddress.Parse("8.8.8.8"), 443);
    private static readonly IPEndPoint GoogleDnsTwin = new(IPAddress.Parse("8.8.4.4"), 443);

    [Fact]
    public async Task FullReachesHostLoopbackByName()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using LoopbackServer server = new(ct);
        await using LinuxVm vm = await StartAlpineAsync(
            new()
            {
                Access = NetworkAccess.Full,
                Rules =
                {
                    NetworkRule.Deny("168.63.129.16"),
                    NetworkRule.Deny("1.1.1.0/24", 80),
                    NetworkRule.Deny("8.8.8.8"),
                },
            },
            ct
        );

        ExecResult entry = await vm.ExecAsync(["getent", "hosts", "host.vm.internal"], ct);
        Log(entry.StdOut);
        Assert.Equal(0, entry.ExitCode);
        // Other tests check that this address leads nowhere, which proves nothing unless it's the right one.
        Assert.Equal(MappedLoopback, entry.StdOut.Split(' ', '\t')[0]);

        await AssertReachesHostServerAsync(vm, server, ct);
        await AssertRefusedAsync(
            vm,
            [CloudMetadata, new(IPAddress.Parse("168.63.129.16"), 80), PublicWeb, GoogleDns],
            ct
        );
        await AssertConnectsAsync(vm, PublicHttps, ct);
        await AssertConnectsAsync(vm, GoogleDnsTwin, ct);
    }

    [Fact]
    public async Task AllowRulesOpenOnlyWhatTheyName()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        IPEndPoint? lanService = HostServiceOnALanAddress();
        NetworkOptions network = new()
        {
            Access = NetworkAccess.None,
            Rules = { NetworkRule.Allow("1.1.1.0/24", port: 80) },
        };
        if (lanService is not null)
            network.Rules.Add(NetworkRule.Allow($"{lanService.Address}", lanService.Port));
        await using LinuxVm vm = await StartAlpineAsync(network, ct);

        await AssertConnectsAsync(vm, PublicWeb, ct);
        if (lanService is not null)
            await AssertConnectsAsync(vm, lanService, ct);
        await AssertRefusedAsync(
            vm,
            [PublicHttps, new(IPAddress.Parse("8.8.8.8"), 53), CloudMetadata],
            ct
        );
    }

    [Fact]
    public async Task AllowingEveryAddressLeavesHostLoopbackAndCloudMetadataClosed()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using LoopbackServer server = new(ct);
        await using LinuxVm vm = await StartAlpineAsync(
            new()
            {
                Rules = { NetworkRule.Allow("0.0.0.0/0") },
                Ports = { new(Host: 0, Guest: 9) },
            },
            ct
        );

        await AssertConnectsAsync(vm, PublicWeb, ct);
        await AssertRefusedAsync(vm, [CloudMetadata], ct);
        await AssertForwardingDoesNotOpenHostLoopbackAsync(vm, server, ct);
    }

    [Fact]
    public async Task PublicReachesTheInternetButNotTheLanOrTheHost()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(180);
        using LoopbackServer server = new(ct);
        IPEndPoint? lanService = HostServiceOnALanAddress();

        if (lanService is not null)
        {
            // With Full the guest reaches it, so the refusal below comes from the filter.
            await using LinuxVm open = await StartAlpineAsync(
                new() { Access = NetworkAccess.Full },
                ct
            );
            await AssertConnectsAsync(open, lanService, ct);
        }

        // Public is the default.
        await using LinuxVm vm = await StartAlpineAsync(
            new() { Ports = { new(Host: 0, Guest: 9) } },
            ct
        );

        await AssertDownloadsOverHttpsAsync(vm, ct);

        List<IPEndPoint> refused =
        [
            new(IPAddress.Parse("10.255.255.1"), 80),
            new(IPAddress.Parse("172.16.0.1"), 80),
            new(IPAddress.Parse("192.168.0.1"), 80),
            CloudMetadata,
        ];
        if (lanService is not null)
            refused.Add(lanService);
        await AssertRefusedAsync(vm, refused, ct);
        await AssertForwardingDoesNotOpenHostLoopbackAsync(vm, server, ct);

        ExecResult entry = await vm.ExecAsync(["getent", "hosts", "host.vm.internal"], ct);
        Assert.NotEqual(0, entry.ExitCode);
        ExecResult ipv6 = await vm.ExecAsync(["ip", "-6", "addr", "show", "scope", "global"], ct);
        Assert.True(
            ipv6.StdOut.Trim().Length == 0,
            $"The guest has a global IPv6 address: {ipv6.StdOut}"
        );
    }

    [Fact]
    public async Task LocalReachesTheHostAndLanButNotTheInternet()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using LoopbackServer server = new(ct);
        IPEndPoint? lanService = HostServiceOnALanAddress();
        await using LinuxVm vm = await StartAlpineAsync(new() { Access = NetworkAccess.Local }, ct);

        await AssertReachesHostServerAsync(vm, server, ct);
        if (lanService is not null)
            await AssertConnectsAsync(vm, lanService, ct);

        await AssertRefusedAsync(
            vm,
            [
                new(IPAddress.Parse("1.1.1.1"), 80),
                new(IPAddress.Parse("8.8.8.8"), 53),
                CloudMetadata,
            ],
            ct
        );
        // DNS still works: the gateway answers it.
        ExecResult dns = await vm.ExecAsync(["nslookup", "example.com"], ct);
        Assert.True(dns.ExitCode == 0, dns.StdOut + dns.StdErr);
    }

    [Fact]
    public async Task NoneReachesNothingButForwardedPortsWork()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartEchoServersAsync(
            new() { Access = NetworkAccess.None },
            ct
        );

        // The replies go to the host's loopback through the NAT's mapped address, which None refuses for anything
        // the guest starts; replies to a forwarded port's clients must still get through.
        await AssertEchoesAsync(vm, ct);

        List<IPEndPoint> refused =
        [
            new(IPAddress.Parse("1.1.1.1"), 80),
            new(IPAddress.Parse("192.168.0.1"), 80),
        ];
        IPEndPoint? lanService = HostServiceOnALanAddress();
        if (lanService is not null)
            refused.Add(lanService);
        await AssertRefusedAsync(vm, refused, ct);

        // No DNS either: a name lookup through the host would carry data out.
        ExecResult resolv = await vm.ExecAsync(["grep", "nameserver", "/etc/resolv.conf"], ct);
        Assert.Equal(1, resolv.ExitCode);
        ExecResult lookup = await vm.ExecAsync(
            ["timeout", "8", "nslookup", "example.com", Gateway],
            ct
        );
        Log($"nslookup: {lookup}");
        Assert.NotEqual(0, lookup.ExitCode);
        string overTcp = await GuestProbeAsync(vm, IPAddress.Parse(Gateway), 53, ct);
        Log($"DNS over TCP: {overTcp}");
        Assert.DoesNotContain("rc=0", overTcp, StringComparison.Ordinal);
    }

    private static async Task AssertReachesHostServerAsync(
        LinuxVm vm,
        LoopbackServer server,
        CancellationToken ct
    )
    {
        string reply = await GuestConnectAsync(vm, "host.vm.internal", server.Port, ct);
        Assert.True(reply.Contains(LoopbackServer.Greeting, StringComparison.Ordinal), reply);
    }

    /// <summary>
    /// A forwarded connection from 127.0.0.1 maps the host's loopback into the guest subnet for the replies; the guest
    /// still can't open connections through that address.
    /// </summary>
    private static async Task AssertForwardingDoesNotOpenHostLoopbackAsync(
        LinuxVm vm,
        LoopbackServer server,
        CancellationToken ct
    )
    {
        using (TcpClient client = new())
        {
            await client.ConnectAsync(IPAddress.Loopback, vm.Ports.Single().Host, ct);
            try
            {
                _ = await client.GetStream().ReadAsync(new byte[1], ct);
            }
            catch (IOException) { } // the guest resets it
        }
        await Task.Delay(500, ct);
        string mapped = await GuestConnectAsync(vm, MappedLoopback, server.Port, ct);
        Assert.False(
            mapped.Contains(LoopbackServer.Greeting, StringComparison.Ordinal),
            $"The guest reached the host's loopback: {mapped}"
        );
    }

    private static async Task AssertConnectsAsync(
        LinuxVm vm,
        IPEndPoint target,
        CancellationToken ct
    )
    {
        string probe = await GuestProbeAsync(vm, target.Address, target.Port, ct);
        Log($"{target}: {probe.Trim()}");
        Assert.Contains("rc=0", probe, StringComparison.Ordinal);
    }

    /// <summary>The guest's connection to each target is refused at once.</summary>
    private static async Task AssertRefusedAsync(
        LinuxVm vm,
        IEnumerable<IPEndPoint> targets,
        CancellationToken ct
    )
    {
        foreach (IPEndPoint target in targets)
        {
            string probe = await GuestProbeAsync(vm, target.Address, target.Port, ct);
            Log($"{target}: {probe.Trim()}");
            Assert.True(
                probe.Contains("rc=1\n", StringComparison.Ordinal), // a timeout is rc=143
                $"{target} was not refused at once: {probe}"
            );
        }
    }

    /// <summary>
    /// Connect from the guest without sending anything. BusyBox nc exits 0 once connected and 1 when refused; timeout
    /// makes a hung connect 143.
    /// </summary>
    private static async Task<string> GuestProbeAsync(
        LinuxVm vm,
        IPAddress host,
        int port,
        CancellationToken ct
    )
    {
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", $"timeout 3 nc {host} {port} </dev/null; echo rc=$?"],
            ct
        );
        return r.StdOut + r.StdErr;
    }

    /// <summary>Connect from the guest with BusyBox nc and return what it read, plus its exit code.</summary>
    private static async Task<string> GuestConnectAsync(
        LinuxVm vm,
        string host,
        int port,
        CancellationToken ct
    )
    {
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", $"echo | timeout 4 nc {host} {port}; echo rc=$?"],
            ct
        );
        return r.StdOut + r.StdErr;
    }

    /// <summary>
    /// A port this host already listens on at a LAN address (such as SMB on Windows or SSH on Linux). Opening one
    /// here could raise a firewall prompt. Null when there is none, and the check that needs it is left out.
    /// </summary>
    private static IPEndPoint? HostServiceOnALanAddress()
    {
        IPEndPoint? service = FindHostServiceOnALanAddress();
        Log(
            $"host service on a LAN address: {service?.ToString() ?? "none, so that check is skipped"}"
        );
        return service;
    }

    private static IPEndPoint? FindHostServiceOnALanAddress()
    {
        List<IPAddress> lan = LanAddresses();
        if (lan.Count == 0)
            return null;
        foreach (
            IPEndPoint l in IPGlobalProperties
                .GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .OrderBy(l => l.Port)
        )
        {
            if (l.Address.Equals(IPAddress.Any))
                return new IPEndPoint(lan[0], l.Port);
            if (lan.Contains(l.Address))
                return l;
        }
        return null;
    }
}
