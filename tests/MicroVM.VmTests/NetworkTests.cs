using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MicroVM.Tests;

namespace MicroVM.VmTests;

/// <summary>NAT networking, port forwarding and DNS (SPEC sections 9 and 13).</summary>
[Trait("Category", "Vm")]
public class NetworkTests
{
    // The guest's side of the NAT.
    const string GuestSubnet = "192.168.127.0/24";
    const string Gateway = "192.168.127.1";
    const string MappedLoopback = "192.168.127.254";

    /// <summary>Clouds serve a machine's credentials here; GitHub's runners are cloud machines.</summary>
    static readonly IPEndPoint CloudMetadata = new(IPAddress.Parse("169.254.169.254"), 80);
    static readonly IPEndPoint PublicWeb = new(IPAddress.Parse("1.1.1.1"), 80);
    static readonly IPEndPoint PublicHttps = new(IPAddress.Parse("1.1.1.1"), 443);

    /// <summary>One service at two addresses: with one denied, the other shows it's the rule that refuses.</summary>
    static readonly IPEndPoint GoogleDns = new(IPAddress.Parse("8.8.8.8"), 443);
    static readonly IPEndPoint GoogleDnsTwin = new(IPAddress.Parse("8.8.4.4"), 443);

    static CancellationToken Timeout(int seconds = 120) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    [Fact]
    public async Task AForwardedPortInAConsoleAppAnswersOnLoopbackOnly()
    {
        VmTest.RequireHypervisor();
        const int port = 8080;
        Assert.True(
            IPGlobalProperties
                .GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .All(e => e.Port != port),
            $"Port {port} is already in use on this machine; this test needs it."
        );
        CancellationToken ct = Timeout(240);

        using ConsoleVmApp nginx = await ConsoleVmApp.StartAsync(
            ct,
            ["--port", $"{port}:80", "nginx:alpine"]
        );
        await nginx.WaitForLogAsync("Ready.", TimeSpan.FromMinutes(3), ct);

        Assert.Contains("Welcome to nginx", await GetPageAsync(port, ct), StringComparison.Ordinal);
        AssertListensOnLoopbackOnly(port);
        await AssertLanAddressesDontAnswerAsync(port, ct);
        await HostDriver.Current.AssertOpenVmmHasNoFirewallRuleAsync(ct);

        await nginx.PressCtrlCAndWaitForExitAsync(ct);
        Assert.Contains("Stopped.", nginx.Log, StringComparison.Ordinal);
    }

    /// <summary>The image's access log is a link to /dev/stdout.</summary>
    [Fact]
    public async Task NginxLogsRequestsOnItsStandardOutput()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "nginx:alpine",
                Network = new()
                {
                    Access = NetworkAccess.None,
                    Ports = { new PortForward(Host: 0, Guest: 80) },
                },
            },
            ct
        );
        await GetPageAsync(vm.Ports[0].Host, ct);

        using StreamReader log = new(Require.NotNull(vm.MainProcess).StandardOutput);
        string? line;
        do line = await log.ReadLineAsync(ct);
        while (line?.Contains("\"GET / HTTP/1.1\" 200", StringComparison.Ordinal) == false);
        Assert.NotNull(line);
    }

    /// <summary>The page at 127.0.0.1:port. StartAsync doesn't wait for nginx to listen (SPEC section 5), so this retries.</summary>
    static async Task<string> GetPageAsync(int port, CancellationToken ct)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
        return await RetryAsync(
            token => http.GetStringAsync($"http://127.0.0.1:{port}/", token),
            ct
        );
    }

    /// <summary>Every listener on the port is a loopback address: the LAN address a firewall prompt is raised for is never bound.</summary>
    static void AssertListensOnLoopbackOnly(int port)
    {
        List<IPEndPoint> listeners =
        [
            .. IPGlobalProperties
                .GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Where(e => e.Port == port),
        ];
        Log($"listeners on {port}: {string.Join(", ", listeners)}");
        Assert.NotEmpty(listeners);
        Assert.All(listeners, e =>
            Assert.True(IPAddress.IsLoopback(e.Address), $"{e} is not a loopback address.")
        );
    }

    /// <summary>Connecting to the port on this machine's LAN addresses, as another machine would, gets no answer.</summary>
    static async Task AssertLanAddressesDontAnswerAsync(int port, CancellationToken ct)
    {
        List<IPAddress> lan = LanAddresses();
        Log($"LAN addresses tried: {string.Join(", ", lan)}");
        foreach (IPAddress address in lan)
            Assert.False(
                await CanConnectAsync(address, port, ct),
                $"{address}:{port} accepted a connection."
            );
    }

    [Fact]
    public async Task GuestResolvesDnsAndDownloadsOverHttps()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", Command = [] }, // default network: NAT, no ports
            ct
        );

        ExecResult dns = await vm.ExecAsync(["nslookup", "dl-cdn.alpinelinux.org"], ct);
        Log(dns.StdOut + dns.StdErr);
        Assert.Equal(0, dns.ExitCode);
        Assert.Contains("Address", dns.StdOut, StringComparison.Ordinal);

        await AssertDownloadsOverHttpsAsync(vm, ct);

        ExecResult apk = await vm.ExecAsync(["apk", "update"], ct);
        Log(apk.StdOut + apk.StdErr);
        Assert.True(apk.ExitCode == 0, apk.StdErr);
        Assert.Contains("OK:", apk.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TcpAndUdpAreForwardedAndPortZeroPicksAPort()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartEchoServersAsync(new(), ct);

        Assert.Equal(2, vm.Ports.Count);
        PortForward tcp = Forward(vm, PortProtocol.Tcp);
        PortForward udp = Forward(vm, PortProtocol.Udp);
        Assert.Equal(7000, tcp.Guest);
        Assert.Equal(7001, udp.Guest);
        Assert.InRange(tcp.Host, 1, 65535);
        Assert.InRange(udp.Host, 1, 65535);
        Assert.Equal(IPAddress.Loopback, tcp.HostAddress);
        Log($"tcp {tcp.Host} -> 7000, udp {udp.Host} -> 7001");
        await AssertEchoesAsync(vm, ct);
    }

    /// <summary>
    /// An alpine VM with TCP (7000) and UDP (7001) echo servers, both forwarded from host ports the library picks.
    /// </summary>
    static async Task<LinuxVm> StartEchoServersAsync(NetworkOptions network, CancellationToken ct)
    {
        network.Ports.Add(new(Host: 0, Guest: 7000));
        network.Ports.Add(new(Host: 0, Guest: 7001) { Protocol = PortProtocol.Udp });
        return await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                // BusyBox nc -u -l hands the first datagram's peer to cat.
                Command =
                [
                    "sh",
                    "-c",
                    "nc -lk -p 7000 -e cat & while :; do nc -u -l -p 7001 -e cat; done",
                ],
                Network = network,
            },
            ct
        );
    }

    static PortForward Forward(LinuxVm vm, PortProtocol protocol) =>
        vm.Ports.Single(p => p.Protocol == protocol);

    /// <summary>The guest's TCP and UDP echo servers answer on their forwarded host loopback ports.</summary>
    static async Task AssertEchoesAsync(LinuxVm vm, CancellationToken ct)
    {
        int tcpPort = Forward(vm, PortProtocol.Tcp).Host;
        int udpPort = Forward(vm, PortProtocol.Udp).Host;

        // TCP: the server may need a moment after StartAsync returns, so retry the connection. The host side accepts
        // before the guest listens, so a refused connection shows up as an early close, not a connect error.
        string reply = await RetryAsync(
            async token =>
            {
                using TcpClient client = new();
                await client.ConnectAsync(IPAddress.Loopback, tcpPort, token);
                NetworkStream stream = client.GetStream();
                await stream.WriteAsync("hello over tcp\n"u8.ToArray(), token);
                byte[] buffer = new byte[64];
                int read = 0;
                while (read < 15)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(read), token);
                    if (n == 0)
                        throw new IOException($"Closed after {read} bytes.");
                    read += n;
                }
                return Encoding.ASCII.GetString(buffer, 0, read);
            },
            ct
        );
        Assert.Equal("hello over tcp\n", reply);

        // UDP: datagrams can be lost before the listener is up, so resend until one echoes back.
        using UdpClient udpClient = new(new IPEndPoint(IPAddress.Loopback, 0));
        string echoed = await RetryAsync(
            async token =>
            {
                await udpClient.SendAsync(
                    "hello over udp\n"u8.ToArray(),
                    new IPEndPoint(IPAddress.Loopback, udpPort),
                    token
                );
                using CancellationTokenSource wait =
                    CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(TimeSpan.FromSeconds(1));
                UdpReceiveResult result = await udpClient.ReceiveAsync(wait.Token);
                return Encoding.ASCII.GetString(result.Buffer);
            },
            ct
        );
        Assert.Equal("hello over udp\n", echoed);
    }

    [Fact]
    public async Task HostPortInUseFailsStartWithThePortNumber()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        HashSet<string> foldersBefore = RunFolders.Snapshot();
        using TcpListener busy = new(IPAddress.Loopback, 0);
        busy.Start();
        int port = ((IPEndPoint)busy.LocalEndpoint).Port;

        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Command = [],
                    Network = new() { Ports = { new(Host: port, Guest: 80) } },
                },
                ct
            )
        );
        Log(e.Message);
        Assert.Contains($"127.0.0.1:{port}/tcp", e.Message, StringComparison.Ordinal);
        Assert.Contains("already in use", e.Message, StringComparison.Ordinal);

        await HostDriver.AssertNoOwnOpenVmmAsync(ct);
        await RunFolders.AssertNoneLeftBehindAsync(foldersBefore, ct);
    }

    [Fact]
    public async Task NullNetworkMeansNoNetworkDevice()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = null,
            },
            ct
        );
        Assert.Empty(vm.Ports);

        // Only loopback (and the kernel's sit0 tunnel stub); no Ethernet device.
        ExecResult types = await vm.ExecAsync(
            ["sh", "-c", "for d in /sys/class/net/*; do echo \"${d##*/} $(cat $d/type)\"; done"],
            ct
        );
        Log(types.StdOut);
        Assert.Contains("lo 772", types.StdOut, StringComparison.Ordinal);
        Assert.DoesNotContain(" 1\n", types.StdOut, StringComparison.Ordinal); // ARPHRD_ETHER

        ExecResult hosts = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "ping -c 1 -W 2 127.0.0.1 >/dev/null && ping -c 1 -W 2 \"$(hostname)\" >/dev/null && echo ok",
            ],
            ct
        );
        Assert.True(hosts.StdOut == "ok\n", hosts.StdOut + hosts.StdErr);
    }

    [Fact]
    public async Task FullReachesHostLoopbackByName()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using LoopbackServer server = new(ct);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = new()
                {
                    Access = NetworkAccess.Full,
                    Rules =
                    {
                        NetworkRule.Deny("168.63.129.16"),
                        NetworkRule.Deny("1.1.1.0/24", 80),
                        NetworkRule.Deny("8.8.8.8"),
                    },
                },
            },
            ct
        );

        ExecResult entry = await vm.ExecAsync(["getent", "hosts", "host.vm.internal"], ct);
        Log(entry.StdOut);
        Assert.Equal(0, entry.ExitCode);
        IPAddress address = IPAddress.Parse(entry.StdOut.Split(' ', '\t')[0]);
        Assert.True(
            IPNetwork.Parse(GuestSubnet).Contains(address),
            $"{address} is not in the guest subnet."
        );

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
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = network,
            },
            ct
        );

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
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = new()
                {
                    Rules = { NetworkRule.Allow("0.0.0.0/0") },
                    Ports = { new(Host: 0, Guest: 9) },
                },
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
            await using LinuxVm open = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Command = [],
                    Network = new() { Access = NetworkAccess.Full },
                },
                ct
            );
            await AssertConnectsAsync(open, lanService, ct);
        }

        // Public is the default.
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = new() { Ports = { new(Host: 0, Guest: 9) } },
            },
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
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = new() { Access = NetworkAccess.Local },
            },
            ct
        );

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

    static async Task AssertDownloadsOverHttpsAsync(LinuxVm vm, CancellationToken ct)
    {
        ExecResult https = await vm.ExecAsync(
            ["wget", "-q", "-O", "-", "https://example.com/"],
            ct
        );
        Assert.True(https.ExitCode == 0, https.StdErr);
        Assert.Contains("Example Domain", https.StdOut, StringComparison.Ordinal);
    }

    static async Task AssertReachesHostServerAsync(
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
    static async Task AssertForwardingDoesNotOpenHostLoopbackAsync(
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

    static async Task AssertConnectsAsync(LinuxVm vm, IPEndPoint target, CancellationToken ct)
    {
        string probe = await GuestProbeAsync(vm, target.Address, target.Port, ct);
        Log($"{target}: {probe.Trim()}");
        Assert.Contains("rc=0", probe, StringComparison.Ordinal);
    }

    /// <summary>The guest's connection to each target is refused at once.</summary>
    static async Task AssertRefusedAsync(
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
    static async Task<string> GuestProbeAsync(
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

    /// <summary>
    /// A port this host already listens on at a LAN address (such as SMB on Windows or SSH on Linux). Opening one
    /// here could raise a firewall prompt. Null when there is none, and the check that needs it is left out.
    /// </summary>
    static IPEndPoint? HostServiceOnALanAddress()
    {
        IPEndPoint? service = FindHostServiceOnALanAddress();
        Log(
            $"host service on a LAN address: {service?.ToString() ?? "none, so that check is skipped"}"
        );
        return service;
    }

    static IPEndPoint? FindHostServiceOnALanAddress()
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

    /// <summary>Connect from the guest with BusyBox nc and return what it read, plus its exit code.</summary>
    static async Task<string> GuestConnectAsync(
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

    /// <summary>A TCP server on the host's 127.0.0.1 that greets each connection.</summary>
    sealed class LoopbackServer : IDisposable
    {
        public const string Greeting = "hello-from-host-loopback";
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public LoopbackServer(CancellationToken ct)
        {
            _listener.Start();
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        while (true)
                        {
                            TcpClient c = await _listener.AcceptTcpClientAsync(ct);
                            _ = GreetAsync(c, ct);
                        }
                    }
                    catch (Exception e) when (IsExpected(e)) { }
                },
                ct
            );
        }

        /// <summary>
        /// Greets, then reads until the client closes. Closing with the client's bytes unread would make Windows
        /// send a reset, and a reset can overtake the greeting on its way to the guest.
        /// </summary>
        static async Task GreetAsync(TcpClient c, CancellationToken ct)
        {
            using (c)
                try
                {
                    NetworkStream stream = c.GetStream();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(Greeting + "\n"), ct);
                    c.Client.Shutdown(SocketShutdown.Send);
                    byte[] sink = new byte[256];
                    while (await stream.ReadAsync(sink, ct) > 0) { }
                }
                catch (Exception e) when (IsExpected(e)) { }
        }

        static bool IsExpected(Exception e) =>
            e
                is SocketException
                    or IOException
                    or OperationCanceledException
                    or ObjectDisposedException;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Dispose() => _listener.Stop();
    }

    static async Task<T> RetryAsync<T>(
        Func<CancellationToken, Task<T>> attempt,
        CancellationToken ct
    )
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return await attempt(ct);
            }
            catch (Exception e)
                when (e
                        is SocketException
                            or IOException
                            or HttpRequestException
                            or OperationCanceledException
                    && !ct.IsCancellationRequested
                    && sw.Elapsed < TimeSpan.FromSeconds(20)
                )
            {
                await Task.Delay(200, ct);
            }
        }
    }

    static List<IPAddress> LanAddresses() =>
        [
            .. NetworkInterface
                .GetAllNetworkInterfaces()
                .Where(n =>
                    n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                )
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a =>
                    a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)
                ),
        ];

    static async Task<bool> CanConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        using TcpClient client = new();
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync(address, port, wait.Token);
            return true;
        }
        catch (Exception e)
            when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
