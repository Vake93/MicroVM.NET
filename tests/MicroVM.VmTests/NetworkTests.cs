using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MicroVM.VmTests;

/// <summary>M3: NAT networking, port forwarding and DNS (SPEC sections 9 and 13).</summary>
[Trait("Category", "Vm")]
public class NetworkTests
{
    static CancellationToken Timeout(int seconds = 120) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    [Fact]
    public async Task NginxSampleAnswersOnLoopbackOnly()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows console test.");
        const int port = 8080;
        Assert.True(
            IPGlobalProperties
                .GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .All(e => e.Port != port),
            $"Port {port} is already in use on this machine; the nginx sample needs it."
        );
        CancellationToken ct = Timeout(240);
        string log = Path.Combine(Path.GetTempPath(), $"microvm-nginx-{Guid.NewGuid():N}.log");
        string ctrlc = Tools.Path("tests\\Tools", "CtrlC", "CtrlC.exe");
        string started = await Tools.RunAsync(
            ctrlc,
            ct,
            "start",
            Tools.Path("samples", "Nginx", "Nginx.exe"),
            "--log",
            log
        );
        using Process sample = Process.GetProcessById(
            int.Parse(started.Trim(), CultureInfo.InvariantCulture)
        );
        _ = sample.SafeHandle;
        try
        {
            await WaitForAsync(
                () => ReadLog(log).Contains("Serving", StringComparison.Ordinal),
                TimeSpan.FromMinutes(3),
                ct,
                () => $"The sample did not start. Log:\n{ReadLog(log)}"
            );

            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
            // StartAsync does not wait for nginx to listen (SPEC section 5), so retry until it answers.
            string body = await RetryAsync(
                token => http.GetStringAsync($"http://127.0.0.1:{port}/", token),
                ct
            );
            Assert.Contains("Welcome to nginx", body, StringComparison.Ordinal);

            // The listener is on loopback only: the address a firewall prompt is raised for is never bound.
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

            // From this machine's LAN addresses, as another machine would connect, nothing answers.
            List<IPAddress> lan = LanAddresses();
            Log($"LAN addresses tried: {string.Join(", ", lan)}");
            foreach (IPAddress address in lan)
                Assert.False(
                    await CanConnectAsync(address, port, ct),
                    $"{address}:{port} accepted a connection."
                );

            // No firewall rule was created for openvmm, which answering a firewall prompt would do.
            string rules = await FirewallRulesForAsync("openvmm.exe", ct);
            Assert.True(rules.Length == 0, $"Firewall rules mention openvmm.exe:\n{rules}");

            await Tools.RunAsync(
                ctrlc,
                ct,
                "send",
                sample.Id.ToString(CultureInfo.InvariantCulture)
            );
            await sample.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.Contains("Stopped.", ReadLog(log), StringComparison.Ordinal);
        }
        finally
        {
            if (!sample.HasExited)
                sample.Kill(entireProcessTree: true);
            Log(ReadLog(log));
            File.Delete(log);
        }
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

        ExecResult https = await vm.ExecAsync(
            ["wget", "-q", "-O", "-", "https://example.com/"],
            ct
        );
        Assert.True(https.ExitCode == 0, https.StdErr);
        Assert.Contains("Example Domain", https.StdOut, StringComparison.Ordinal);

        // A real download: apk fetches its package indexes over HTTPS.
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
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                // TCP and UDP echo servers. BusyBox nc -u -l hands the first datagram's peer to cat.
                Command =
                [
                    "sh",
                    "-c",
                    "nc -lk -p 7000 -e cat & while :; do nc -u -l -p 7001 -e cat; done",
                ],
                Network = new()
                {
                    Ports =
                    {
                        new(Host: 0, Guest: 7000),
                        new(Host: 0, Guest: 7001) { Protocol = PortProtocol.Udp },
                    },
                },
            },
            ct
        );

        Assert.Equal(2, vm.Ports.Count);
        PortForward tcp = vm.Ports.Single(p => p.Protocol == PortProtocol.Tcp);
        PortForward udp = vm.Ports.Single(p => p.Protocol == PortProtocol.Udp);
        Assert.Equal(7000, tcp.Guest);
        Assert.Equal(7001, udp.Guest);
        Assert.InRange(tcp.Host, 1, 65535);
        Assert.InRange(udp.Host, 1, 65535);
        Assert.Equal(IPAddress.Loopback, tcp.HostAddress);
        Log($"tcp {tcp.Host} -> 7000, udp {udp.Host} -> 7001");

        // TCP: the server may need a moment after StartAsync returns, so retry the connection. The host side accepts
        // before the guest listens, so a refused connection shows up as an early close, not a connect error.
        string reply = await RetryAsync(
            async token =>
            {
                using TcpClient client = new();
                await client.ConnectAsync(IPAddress.Loopback, tcp.Host, token);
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
                    new IPEndPoint(IPAddress.Loopback, udp.Host),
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
        HashSet<string> dirsBefore = LifecycleTests.RunDirectories();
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

        await LifecycleTests.AssertNoOwnOpenVmmAsync(ct);
        Assert.Empty(LifecycleTests.RunDirectories().Except(dirsBefore));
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

        // Loopback still works, and the hostname resolves.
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
    public async Task AllowHostAccessReachesHostLoopbackByName()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using LoopbackServer server = new(ct);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = new() { AllowHostAccess = true },
            },
            ct
        );

        ExecResult entry = await vm.ExecAsync(["getent", "hosts", "host.vm.internal"], ct);
        Log(entry.StdOut);
        Assert.Equal(0, entry.ExitCode);
        IPAddress address = IPAddress.Parse(entry.StdOut.Split(' ', '\t')[0]);
        Assert.True(
            IPNetwork.Parse("192.168.127.0/24").Contains(address),
            $"{address} is not in the guest subnet."
        );

        string reply = await GuestConnectAsync(vm, "host.vm.internal", server.Port, ct);
        Assert.True(reply.Contains(LoopbackServer.Greeting, StringComparison.Ordinal), reply);
    }

    /// <summary>
    /// Records a limit of the NAT (SPEC section 11): with AllowHostAccess off, the host's loopback is out of reach
    /// until something on the host connects to a forwarded port from 127.0.0.1. The NAT then maps 127.0.0.1 into the
    /// guest subnet for the replies, and the mapping works both ways. If an OpenVMM update changes this, update the
    /// AllowHostAccess docs.
    /// </summary>
    [Fact]
    public async Task WithoutAllowHostAccessHostLoopbackOpensAfterAForwardedConnection()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        using LoopbackServer server = new(ct);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = new() { Ports = { new(Host: 0, Guest: 9) } }, // nothing listens on 9
            },
            ct
        );

        ExecResult entry = await vm.ExecAsync(["getent", "hosts", "host.vm.internal"], ct);
        Assert.NotEqual(0, entry.ExitCode);
        // The NAT allocates from the top of the subnet.
        const string mapped = "192.168.127.254";
        string before = await GuestConnectAsync(vm, mapped, server.Port, ct);
        Assert.False(
            before.Contains(LoopbackServer.Greeting, StringComparison.Ordinal),
            $"The guest reached the host's loopback before any forwarded connection: {before}"
        );

        using (TcpClient client = new())
        {
            await client.ConnectAsync(IPAddress.Loopback, vm.Ports.Single().Host, ct);
            try
            {
                _ = await client.GetStream().ReadAsync(new byte[1], ct);
            }
            catch (IOException) { } // the guest resets it
        }

        // consomme creates the mapping when it accepts the host's connection, which can lag behind the host's
        // connect under load, so allow a few attempts.
        string after = "";
        for (int attempt = 0; attempt < 5; attempt++)
        {
            after = await GuestConnectAsync(vm, mapped, server.Port, ct);
            if (after.Contains(LoopbackServer.Greeting, StringComparison.Ordinal))
                break;
            await Task.Delay(500, ct);
        }
        Log($"before: {before.Trim()}; after: {after.Trim()}");
        Assert.True(
            after.Contains(LoopbackServer.Greeting, StringComparison.Ordinal),
            $"The guest did not reach the host's loopback via {mapped} after a forwarded connection: {after}"
        );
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

    static string ReadLog(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    static async Task WaitForAsync(
        Func<bool> condition,
        TimeSpan timeout,
        CancellationToken ct,
        Func<string> message
    )
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > timeout)
                Assert.Fail(message());
            await Task.Delay(100, ct);
        }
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

    /// <summary>Firewall rules whose program path ends with the given file name, one per line.</summary>
    static async Task<string> FirewallRulesForAsync(string exe, CancellationToken ct)
    {
        ProcessStartInfo psi = new("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (
            string a in new[]
            {
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                $"Get-NetFirewallApplicationFilter | Where-Object {{ $_.Program -like '*\\{exe}' }} | ForEach-Object {{ $_.Program }}",
            }
        )
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start powershell.exe.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        Assert.True(p.ExitCode == 0, $"Reading firewall rules failed: {await stderr}");
        return (await stdout).Trim();
    }
}
