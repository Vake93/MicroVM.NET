using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MicroVM.Hosting;
using MicroVM.Tests;

namespace MicroVM.VmTests;

/// <summary>
/// NAT networking, port forwarding and DNS (SPEC sections 9 and 13). The access levels and rules are in
/// NetworkTests.Access.cs.
/// </summary>
[Trait("Category", "Vm")]
public partial class NetworkTests
{
    private static CancellationToken Timeout(int seconds = 120) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    /// <summary>An alpine VM with no main process.</summary>
    private static Task<LinuxVm> StartAlpineAsync(NetworkOptions? network, CancellationToken ct) =>
        LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                Network = network,
            },
            ct
        );

    [Fact]
    public async Task AForwardedPortInAConsoleAppAnswersOnLoopbackOnly()
    {
        VmTest.RequireHypervisor();
        int port = NetworkPlan.FreePort(VmProtocol.Tcp, IPAddress.Loopback, HostPlatforms.Current);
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
                    Ports = { new PortForward(HostPort: 0, GuestPort: 80) },
                },
            },
            ct
        );
        await vm.WaitForListenerAsync(80, ct);
        await GetPageAsync(vm.Ports[0].HostPort, ct);

        using StreamReader log = new(Require.NotNull(vm.MainProcess).StandardOutput);
        string? line;
        do line = await log.ReadLineAsync(ct);
        while (line?.Contains("\"GET / HTTP/1.1\" 200", StringComparison.Ordinal) == false);
        Assert.NotNull(line);
    }

    [Fact]
    public async Task GuestResolvesDnsAndDownloadsOverHttps()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "alpine", StartMainProcess = false }, // default network: NAT, no ports
            ct
        );

        ExecResult dns = await vm.ExecAsync(["nslookup", "dl-cdn.alpinelinux.org"], ct);
        Log(dns.StandardOutput + dns.StandardError);
        Assert.Equal(0, dns.ExitCode);
        Assert.Contains("Address", dns.StandardOutput, StringComparison.Ordinal);

        await AssertDownloadsOverHttpsAsync(vm, ct);

        ExecResult apk = await vm.ExecAsync(["apk", "update"], ct);
        Log(apk.StandardOutput + apk.StandardError);
        Assert.True(apk.ExitCode == 0, apk.StandardError);
        Assert.Contains("OK:", apk.StandardOutput, StringComparison.Ordinal);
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
        Assert.Equal(7000, tcp.GuestPort);
        Assert.Equal(7001, udp.GuestPort);
        Assert.InRange(tcp.HostPort, 1, 65535);
        Assert.InRange(udp.HostPort, 1, 65535);
        Assert.Equal(IPAddress.Loopback, tcp.HostAddress);
        Log($"tcp {tcp.HostPort} -> 7000, udp {udp.HostPort} -> 7001");
        await AssertEchoesAsync(vm, ct);
    }

    [Fact]
    public async Task AnotherSubnetWorksLikeTheDefault()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using LoopbackServer server = new(ct);
        await using LinuxVm vm = await StartEchoServersAsync(
            new() { Cidr = "10.77.0.0/16", Access = NetworkAccess.Local },
            ct
        );

        ExecResult address = await vm.ExecAsync(["ip", "-4", "addr", "show"], ct);
        Assert.Contains("inet 10.77.0.2/16 ", address.StandardOutput, StringComparison.Ordinal);
        ExecResult resolv = await vm.ExecAsync(["cat", "/etc/resolv.conf"], ct);
        Assert.Equal("nameserver 10.77.0.1\n", resolv.StandardOutput);

        await AssertEchoesAsync(vm, ct);
        await AssertReachesHostServerAsync(vm, server, ct);
        ExecResult dns = await vm.ExecAsync(["nslookup", "example.com"], ct);
        Assert.True(dns.ExitCode == 0, dns.StandardOutput + dns.StandardError);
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
            StartAlpineAsync(new() { Ports = { new(HostPort: port, GuestPort: 80) } }, ct)
        );
        Log(e.Message);
        Assert.Contains($"127.0.0.1:{port}/tcp", e.Message, StringComparison.Ordinal);
        Assert.Contains("already in use", e.Message, StringComparison.Ordinal);

        await HostDriver.AssertNoOwnOpenVmmAsync(ct);
        await RunFolders.AssertNoneLeftBehindAsync(foldersBefore, ct);
    }

    [Fact]
    public async Task WithoutANetworkTheGuestHasNoWayOutAndFilesGoThroughTheApp()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await StartAlpineAsync(null, ct);
        Assert.Empty(vm.Ports);

        // Only loopback (and the kernel's sit0 tunnel stub); no Ethernet device.
        ExecResult types = await vm.ExecAsync(
            ["sh", "-c", "for d in /sys/class/net/*; do echo \"${d##*/} $(cat $d/type)\"; done"],
            ct
        );
        Log(types.StandardOutput);
        Assert.Contains("lo 772", types.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(" 1\n", types.StandardOutput, StringComparison.Ordinal); // ARPHRD_ETHER

        ExecResult hosts = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "ping -c 1 -W 2 127.0.0.1 >/dev/null && ping -c 1 -W 2 \"$(hostname)\" >/dev/null && echo ok",
            ],
            ct
        );
        Assert.True(hosts.StandardOutput == "ok\n", hosts.StandardOutput + hosts.StandardError);

        // No route, share or host command either.
        ExecResult ways = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "tail -n +2 /proc/net/route; grep virtiofs /proc/mounts; ls -d /run/host 2>/dev/null; echo end",
            ],
            ct
        );
        Assert.Equal("end\n", ways.StandardOutput);

        await vm.WriteFileAsync(
            "/work/main.sh",
            "echo done >/work/result"u8.ToArray(),
            cancellationToken: ct
        );
        ExecResult script = await vm.ExecAsync(["sh", "/work/main.sh"], ct);
        Assert.True(script.ExitCode == 0, script.StandardError);
        Assert.Equal("done\n"u8.ToArray(), await vm.ReadFileAsync("/work/result", ct));
    }

    /// <summary>The page at 127.0.0.1:port.</summary>
    private static async Task<string> GetPageAsync(int port, CancellationToken ct)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
        return await http.GetStringAsync($"http://127.0.0.1:{port}/", ct);
    }

    /// <summary>Every listener on the port is a loopback address: the LAN address a firewall prompt is raised for is never bound.</summary>
    private static void AssertListensOnLoopbackOnly(int port)
    {
        List<IPEndPoint> listeners = [.. TcpListeners().Where(e => e.Port == port)];
        Log($"listeners on {port}: {string.Join(", ", listeners)}");
        Assert.NotEmpty(listeners);
        Assert.All(listeners, e =>
            Assert.True(IPAddress.IsLoopback(e.Address), $"{e} is not a loopback address.")
        );
    }

    private static IEnumerable<IPEndPoint> TcpListeners() =>
        OperatingSystem.IsMacOS()
            ? MacTcpListeners()
            : IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();

    /// <summary>
    /// Every process's TCP listeners, from lsof. On macOS, .NET's GetActiveTcpListeners showed only this process's
    /// (and netstat, started from .NET, printed nothing). With -Ftn each socket has a line with "t" and its type, "tIPv4"
    /// or "tIPv6", then one with "n" and its name: "n127.0.0.1:8080", "n[::1]:8080" or "n*:8080". lsof exits 1 when
    /// there are none.
    /// </summary>
    private static List<IPEndPoint> MacTcpListeners()
    {
        ProcessStartInfo start = new("lsof", ["-nP", "-iTCP", "-sTCP:LISTEN", "-Ftn"])
        {
            RedirectStandardOutput = true,
        };
        using Process lsof = Require.NotNull(Process.Start(start));
        string output = lsof.StandardOutput.ReadToEnd();
        lsof.WaitForExit();
        List<IPEndPoint> listeners = [];
        IPAddress any = IPAddress.Any;
        foreach (string line in output.Split('\n'))
        {
            if (line.StartsWith('t'))
                any = line == "tIPv6" ? IPAddress.IPv6Any : IPAddress.Any;
            if (!line.StartsWith('n'))
                continue;
            int colon = line.LastIndexOf(':');
            string address = line[1..colon].Trim('[', ']');
            IPAddress ip = address == "*" ? any : IPAddress.Parse(address);
            listeners.Add(
                new IPEndPoint(ip, int.Parse(line[(colon + 1)..], CultureInfo.InvariantCulture))
            );
        }
        return listeners;
    }

    /// <summary>Connecting to the port on this machine's LAN addresses, as another machine would, gets no answer.</summary>
    private static async Task AssertLanAddressesDontAnswerAsync(int port, CancellationToken ct)
    {
        List<IPAddress> lan = LanAddresses();
        Log($"LAN addresses tried: {string.Join(", ", lan)}");
        foreach (IPAddress address in lan)
            Assert.False(
                await CanConnectAsync(address, port, ct),
                $"{address}:{port} accepted a connection."
            );
    }

    private static List<IPAddress> LanAddresses() =>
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

    private static async Task<bool> CanConnectAsync(
        IPAddress address,
        int port,
        CancellationToken ct
    )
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

    /// <summary>
    /// An alpine VM with TCP (7000) and UDP (7001) echo servers, both forwarded from host ports the library picks.
    /// </summary>
    private static async Task<LinuxVm> StartEchoServersAsync(
        NetworkOptions network,
        CancellationToken ct
    )
    {
        network.Ports.Add(new(HostPort: 0, GuestPort: 7000));
        network.Ports.Add(new(HostPort: 0, GuestPort: 7001) { Protocol = PortProtocol.Udp });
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

    private static PortForward Forward(LinuxVm vm, PortProtocol protocol) =>
        vm.Ports.Single(p => p.Protocol == protocol);

    /// <summary>The guest's TCP and UDP echo servers answer on their forwarded host loopback ports.</summary>
    private static async Task AssertEchoesAsync(LinuxVm vm, CancellationToken ct)
    {
        PortForward tcp = Forward(vm, PortProtocol.Tcp);
        await vm.WaitForListenerAsync(tcp.GuestPort, ct);
        await AssertTcpEchoAsync(tcp.HostPort, ct);
        PortForward udp = Forward(vm, PortProtocol.Udp);
        await vm.WaitForListenerAsync(udp.GuestPort, ct, PortProtocol.Udp);
        await AssertUdpEchoAsync(udp.HostPort, ct);
    }

    private static async Task AssertTcpEchoAsync(int port, CancellationToken ct)
    {
        byte[] message = "hello over tcp\n"u8.ToArray();
        using TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, port, ct);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(message, ct);
        byte[] reply = new byte[message.Length];
        await stream.ReadExactlyAsync(reply, ct);
        Assert.Equal(message, reply);
    }

    private static async Task AssertUdpEchoAsync(int port, CancellationToken ct)
    {
        byte[] message = "hello over udp\n"u8.ToArray();
        using UdpClient client = new(new IPEndPoint(IPAddress.Loopback, 0));
        await client.SendAsync(message, new IPEndPoint(IPAddress.Loopback, port), ct);
        UdpReceiveResult echo = await client
            .ReceiveAsync(ct)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(message, echo.Buffer);
    }

    private static async Task AssertDownloadsOverHttpsAsync(LinuxVm vm, CancellationToken ct)
    {
        ExecResult https = await vm.ExecAsync(
            ["wget", "-q", "-O", "-", "https://example.com/"],
            ct
        );
        Assert.True(https.ExitCode == 0, https.StandardError);
        Assert.Contains("Example Domain", https.StandardOutput, StringComparison.Ordinal);
    }
}
