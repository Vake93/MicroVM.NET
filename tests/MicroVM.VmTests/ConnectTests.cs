using System.Net.Sockets;
using System.Security.Cryptography;

namespace MicroVM.VmTests;

/// <summary>LinuxVm.ConnectAsync: TCP servers in the guest, through the agent.</summary>
[Trait("Category", "Vm")]
public class ConnectTests(ConnectTests.OfflineVmFixture fixture)
    : IClassFixture<ConnectTests.OfflineVmFixture>
{
    private static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    /// <summary>The forwarded port of the same server gives an empty answer, which is why ConnectAsync exists.</summary>
    [Theory]
    [InlineData("127.0.0.1", 8001)]
    [InlineData("::1", 8002)]
    [InlineData("0.0.0.0", 8003)]
    public async Task AServerOnLoopbackAnswersWithoutANetwork(string address, int port)
    {
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync(
            $"nc -l -s {address} -p {port} -e cat",
            port,
            ct
        );
        await using VmConnection c = await fixture.Vm.ConnectAsync(port, ct);
        await c.WriteAsync("hello\n"u8.ToArray(), ct);
        byte[] reply = new byte[6];
        await c.ReadExactlyAsync(reply, ct);
        Assert.Equal("hello\n"u8.ToArray(), reply);
    }

    [Fact]
    public async Task HttpClientWorksOverIt()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(180);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions { Image = "nginx:alpine", Network = null },
            ct
        );
        using SocketsHttpHandler handler = new()
        {
            UseProxy = false,
            ConnectCallback = async (context, token) =>
                await vm.ConnectAsync(context.DnsEndPoint.Port, token),
        };
        using HttpClient http = new(handler);
        string page = "";
        while (page.Length == 0)
            try
            {
                page = await http.GetStringAsync(new Uri("http://localhost/"), ct);
            }
            catch (HttpRequestException e)
                when (e.InnerException?.InnerException
                        is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
                )
            {
                await Task.Delay(100, ct); // nginx isn't listening yet
            }
        Assert.Contains("Welcome to nginx", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APortNobodyListensOnIsRefused()
    {
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            fixture.Vm.ConnectAsync(8010, Timeout())
        );
        Assert.Equal("Could not connect to port 8010 in the guest: Connection refused", e.Message);
        Assert.Equal(
            SocketError.ConnectionRefused,
            Assert.IsType<SocketException>(e.InnerException).SocketErrorCode
        );
    }

    /// <summary>The server answers only once it has read everything.</summary>
    [Fact]
    public async Task AHalfCloseReachesTheServerAndItsAnswerComesBack()
    {
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync(
            "nc -l -p 8020 -e sha256sum",
            8020,
            ct
        );
        await using VmConnection c = await fixture.Vm.ConnectAsync(8020, ct);
        byte[] data = RandomNumberGenerator.GetBytes(5_000_000);
        await c.WriteAsync(data, ct);
        await c.CompleteWritesAsync(ct);
        using StreamReader reader = new(c);
        Assert.Equal(
            $"{Convert.ToHexStringLower(SHA256.HashData(data))}  -\n",
            await reader.ReadToEndAsync(ct)
        );
    }

    [Fact]
    public async Task MuchDataGoesBothWaysAtOnceUnchanged()
    {
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync("nc -l -p 8021 -e cat", 8021, ct);
        await using VmConnection c = await fixture.Vm.ConnectAsync(8021, ct);
        byte[] sent = RandomNumberGenerator.GetBytes(64 * 1024 * 1024);
        Task write = Task.Run(
            async () =>
            {
                await c.WriteAsync(sent, ct);
                await c.CompleteWritesAsync(ct);
            },
            ct
        );
        byte[] hash = await SHA256.HashDataAsync(c, ct);
        await write;
        Assert.Equal(SHA256.HashData(sent), hash);
    }

    /// <summary>Also when the server starts to read only after the host has gone.</summary>
    [Fact]
    public async Task WhatWasWrittenBeforeTheCloseArrives()
    {
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync(
            "nc -l -p 8022 -e sh -c 'sleep 2; wc -c >/tmp/count'",
            8022,
            ct
        );
        VmConnection c = await fixture.Vm.ConnectAsync(8022, ct);
        await c.WriteAsync(new byte[8_000_000], ct);
        await c.DisposeAsync();
        Assert.Equal(0, await server.WaitForExitAsync(ct));
        ExecResult r = await fixture.Vm.ExecAsync(["cat", "/tmp/count"], ct);
        Assert.Equal("8000000\n", r.StdOut);
    }

    [Fact]
    public async Task AServerThatDiesBreaksTheConnection()
    {
        CancellationToken ct = Timeout();
        // Killed with unread data in its socket, so the kernel resets the connection.
        await using VmProcess server = await StartServerAsync(
            "nc -l -p 8024 -e sleep 7024",
            8024,
            ct
        );
        await using VmConnection c = await fixture.Vm.ConnectAsync(8024, ct);
        await c.WriteAsync(new byte[1000], ct);
        await Task.Delay(200, ct);
        await fixture.Vm.ExecAsync(["pkill", "-9", "-f", "sleep 7024"], ct);
        IOException e = await Assert.ThrowsAsync<IOException>(() =>
            c.ReadAsync(new byte[1], ct).AsTask()
        );
        Assert.Equal(
            SocketError.ConnectionReset,
            Assert.IsType<SocketException>(e.InnerException).SocketErrorCode
        );
    }

    /// <summary>The agent gives a server that never reads 10 s, and then closes the connection.</summary>
    [Fact]
    public async Task ClosingAConnectionToAServerThatNeverReadsLeavesNothingBehind()
    {
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync(
            "nc -l -p 8025 -e sleep 7025",
            8025,
            ct
        );
        VmConnection c = await fixture.Vm.ConnectAsync(8025, ct);
        using CancellationTokenSource stuck = new(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            c.WriteAsync(new byte[32 * 1024 * 1024], stuck.Token).AsTask()
        );
        await c.DisposeAsync();

        // The agent's end of the connection has 8025 as its remote port.
        string[] agentEnd = ["sh", "-c", "netstat -tn | grep ':8025 *ESTABLISHED'"];
        Assert.Equal(0, (await fixture.Vm.ExecAsync(agentEnd, ct)).ExitCode);
        while ((await fixture.Vm.ExecAsync(agentEnd, ct)).ExitCode == 0)
            await Task.Delay(500, ct);
    }

    [Fact]
    public async Task StoppingTheVmBreaksTheConnection()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(120);
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["nc", "-l", "-p", "80", "-e", "cat"],
                Network = null,
            },
            ct
        );
        await WaitForListenerAsync(vm, 80, ct);
        await using VmConnection c = await vm.ConnectAsync(80, ct);
        await vm.StopAsync(TimeSpan.FromSeconds(1), ct);
        byte[] buffer = new byte[1];
        // cat ends on SIGTERM, so the server may still have closed the connection in order.
        try
        {
            Assert.Equal(0, await c.ReadAsync(buffer, ct));
        }
        catch (IOException) { }
        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.ConnectAsync(80, ct));
    }

    /// <summary>The server answers all the time, and nobody reads the answers.</summary>
    [Fact]
    public async Task WhatWasWrittenArrivesAlsoWhenTheServersAnswersAreNotRead()
    {
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync(
            "nc -l -p 8026 -e tee /tmp/received",
            8026,
            ct
        );
        VmConnection c = await fixture.Vm.ConnectAsync(8026, ct);
        await c.WriteAsync(new byte[900_000], ct);
        await c.DisposeAsync();
        await server.WaitForExitAsync(ct);
        ExecResult r = await fixture.Vm.ExecAsync(["stat", "-c", "%s", "/tmp/received"], ct);
        Assert.Equal("900000\n", r.StdOut);
    }

    /// <summary>The server reads at full speed, so the agent reports progress while the host closes.</summary>
    [Fact]
    public async Task UploadsClosedRightAfterTheLastWriteAreComplete()
    {
        const int Uploads = 100;
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync(
            "nc -lk -p 8027 -e sh -c 'wc -c >>/tmp/uploads'",
            8027,
            ct
        );
        byte[] data = new byte[2_000_000];
        for (int i = 0; i < Uploads; i++)
        {
            VmConnection c = await fixture.Vm.ConnectAsync(8027, ct);
            await c.WriteAsync(data, ct);
            await c.DisposeAsync();
        }
        string[] sizes = [];
        while (sizes.Length < Uploads)
        {
            ExecResult r = await fixture.Vm.ExecAsync(["cat", "/tmp/uploads"], ct);
            sizes = r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            await Task.Delay(50, ct);
        }
        Assert.All(sizes, size => Assert.Equal("2000000", size));
    }

    /// <summary>With one possible source port, the same as the server's, TCP connects a socket to itself.</summary>
    [Fact]
    public async Task APortNobodyListensOnIsRefusedAlsoWhenItIsTheSourcePort()
    {
        CancellationToken ct = Timeout();
        const string Range = "/proc/sys/net/ipv4/ip_local_port_range";
        ExecResult old = await fixture.Vm.ExecAsync(["cat", Range], ct);
        await fixture.Vm.ExecAsync(["sh", "-c", $"echo 8040 8040 >{Range}"], ct);
        try
        {
            LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
                fixture.Vm.ConnectAsync(8040, ct)
            );
            Assert.Equal(
                SocketError.ConnectionRefused,
                Assert.IsType<SocketException>(e.InnerException).SocketErrorCode
            );
            // Nor does the attempt keep the port from the server.
            await using VmProcess server = await StartServerAsync("nc -l -p 8040 -e cat", 8040, ct);
        }
        finally
        {
            await fixture.Vm.ExecAsync(["sh", "-c", $"echo {old.StdOut.Trim()} >{Range}"], ct);
        }
    }

    /// <summary>The server sends this within the grace period and exits. The host reads it late, or late and slowly.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task WhatAServerSendsWhileTheVmStopsArrives(int msBetweenReads)
    {
        const int Size = 4_000_000;
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(120);
        for (int i = 0; i < 5; i++)
        {
            await using LinuxVm vm = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Command =
                    [
                        "nc",
                        "-l",
                        "-p",
                        "80",
                        "-e",
                        "sh",
                        "-c",
                        $"trap 'head -c {Size} /dev/zero; exit' TERM; echo ready; sleep 1000 & wait",
                    ],
                    Network = null,
                },
                ct
            );
            await WaitForListenerAsync(vm, 80, ct);
            await using VmConnection c = await vm.ConnectAsync(80, ct);
            await c.ReadExactlyAsync(new byte["ready\n".Length], ct);
            Task<long> answer = CountLateAsync();
            await vm.StopAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(Size, await answer);

            async Task<long> CountLateAsync()
            {
                await Task.Delay(50, ct); // so the server exits with much of it still in the guest
                return await CountAsync(c, ct, msBetweenReads);
            }
        }
    }

    private static async Task<long> CountAsync(
        Stream stream,
        CancellationToken ct,
        int msBetweenReads = 0
    )
    {
        byte[] buffer = new byte[64 * 1024];
        long count = 0;
        while (await stream.ReadAsync(buffer, ct) is > 0 and int n)
        {
            count += n;
            if (msBetweenReads > 0)
                await Task.Delay(msBetweenReads, ct);
        }
        return count;
    }

    /// <summary>Like a 413: the server answers without reading it all, and its close resets the connection.</summary>
    [Fact]
    public async Task AnAnswerBeforeTheEndOfTheUploadArrives()
    {
        CancellationToken ct = Timeout();
        await using VmProcess server = await StartServerAsync(
            "nc -lk -p 8028 -e sh -c 'head -c 1 >/dev/null; echo too large'",
            8028,
            ct
        );
        byte[] data = new byte[2_000_000];
        for (int i = 0; i < 200; i++)
        {
            await using VmConnection c = await fixture.Vm.ConnectAsync(8028, ct);
            Task<Exception?> upload = Record
                .ExceptionAsync(() => c.WriteAsync(data, ct).AsTask())
                .AsTask();
            using StreamReader reader = new(c, leaveOpen: true);
            Assert.Equal("too large", await reader.ReadLineAsync(ct));
            Assert.True(await upload is null or IOException);
        }
    }

    private async Task<VmProcess> StartServerAsync(string command, int port, CancellationToken ct)
    {
        VmProcess server = await fixture.Vm.StartProcessAsync(
            new ExecOptions { Command = ["sh", "-c", command] },
            ct
        );
        await WaitForListenerAsync(fixture.Vm, port, ct);
        return server;
    }

    private static async Task WaitForListenerAsync(LinuxVm vm, int port, CancellationToken ct)
    {
        string[] listens = ["sh", "-c", $"netstat -ltn | grep -q ':{port} '"];
        while ((await vm.ExecAsync(listens, ct)).ExitCode != 0)
            await Task.Delay(20, ct);
    }

    /// <summary>One alpine VM without a network device.</summary>
    public sealed class OfflineVmFixture : IAsyncLifetime
    {
        private LinuxVm? _vm;

        public LinuxVm Vm
        {
            get
            {
                VmTest.RequireHypervisor();
                return _vm ?? throw new InvalidOperationException("The shared VM did not start.");
            }
        }

        public async ValueTask InitializeAsync()
        {
            if (!LinuxVm.GetCapabilities().CanRun)
                return; // each test skips with the reason
            using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
            _vm = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "alpine",
                    Command = [],
                    Network = null,
                },
                cts.Token
            );
        }

        public async ValueTask DisposeAsync()
        {
            if (_vm is not null)
                await _vm.DisposeAsync();
        }
    }
}
