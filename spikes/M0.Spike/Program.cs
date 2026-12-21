// M0 spike: drive OpenVMM over gRPC from C#. Throwaway code.
// Usage: dotnet run -- boot
using System.Diagnostics;
using System.Text;
using Google.Protobuf.WellKnownTypes;
using M0.Spike;

var command = args.Length > 0 ? args[0] : "boot";
var repo = FindRepoRoot();
var artifacts = Path.Combine(repo, "artifacts");
var openvmm = Environment.GetEnvironmentVariable("M0_OPENVMM")
    ?? Path.Combine(artifacts, "openvmm", "ea38b801", "openvmm.exe");
var kernel = Path.Combine(artifacts, "testkernel", "vmlinux");
var initrd = Path.Combine(artifacts, "testkernel", "initrd");

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var ct = cts.Token;

switch (command)
{
    case "boot":
        return await Boot(ct);
    case "vsock":
        return await VsockTest(ct);
    case "net":
        return await NetTest(ct);
    case "fs":
        return await FsTest(ct);
    case "grpc":
        return await GrpcTest(ct);
    default:
        Console.Error.WriteLine($"unknown command {command}");
        return 2;
}

async Task<int> Boot(CancellationToken ct)
{
    var sw = Stopwatch.StartNew();
    await using var vm = await OpenVmmHost.StartAsync(openvmm, "boot", ct);
    Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] openvmm up, gRPC connected ({vm.Directory})");

    var config = vm.BaseConfig(
        kernel,
        initrd,
        "console=ttyS0 panic=-1 initcall_blacklist=hv_sock_init"
    );
    config.Pcie.RootComplexes[0].RootPorts.Add(OpenVmmHost.Port("rng", new() { Rng = new() }));
    await vm.Client.CreateVMAsync(
        new() { Config = config, LogId = "m0-boot" },
        cancellationToken: ct
    );
    Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] CreateVM ok");

    await vm.ConnectConsoleAsync(ct);
    await vm.Client.ResumeVMAsync(new Empty(), cancellationToken: ct);
    Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] ResumeVM ok");
    vm.StartWaitVm();

    await vm.Console.WaitForAsync("~ # ", ct);
    Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] shell prompt");

    await vm.Console.SendAsync(
        "echo MARK-$((6*7)); ls /sys/bus/pci/devices; cat /proc/cmdline\n",
        ct
    );
    await vm.Console.WaitForAsync("MARK-42", ct);
    await vm.Console.WaitForAsync("~ # ", ct);
    Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] command ran");

    await vm.Console.SendAsync("poweroff -f\n", ct);
    await vm.Halted.WaitAsync(TimeSpan.FromSeconds(15), ct);
    Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] WaitVM returned");

    var props = await vm.Client.PropertiesVMAsync(new(), cancellationToken: ct);
    Console.WriteLine(
        $"PropertiesVM: state={props.State} halt_reason={(props.HasHaltReason ? props.HaltReason : "(none)")}"
    );

    await vm.ShutdownAsync(ct);
    Console.WriteLine(
        $"[{sw.ElapsedMilliseconds} ms] TeardownVM + Quit ok, openvmm exit code {vm.ExitCode}"
    );
    Console.WriteLine("--- console tail ---");
    Console.WriteLine(vm.Console.Tail(2000));
    return 0;
}

// M0.4: exchange bytes with a guest program over virtio-vsock.
async Task<int> VsockTest(CancellationToken ct)
{
    var sw = Stopwatch.StartNew();
    await using var vm = await OpenVmmHost.StartAsync(openvmm, "vsock", ct);

    var echo = File.ReadAllBytes(Path.Combine(artifacts, "guest", "M0.Guest", "M0.Guest"));
    var initrdPath = vm.Path("initrd");
    Cpio.BuildInitrd(
        initrd,
        initrdPath,
        [new("m0", Cpio.Dir, []), new("m0/vsock-echo", Cpio.Exe, echo)]
    );

    var config = vm.BaseConfig(
        kernel,
        initrdPath,
        "console=ttyS0 panic=-1 initcall_blacklist=hv_sock_init"
    );
    config
        .Pcie.RootComplexes[0]
        .RootPorts.Add(
            OpenVmmHost.Port("vsock", new() { Vsock = new() { SocketPath = vm.Path("v.sock") } })
        );
    await vm.Client.CreateVMAsync(new() { Config = config }, cancellationToken: ct);
    await vm.ConnectConsoleAsync(ct);
    await vm.Client.ResumeVMAsync(new Empty(), cancellationToken: ct);
    vm.StartWaitVm();

    await vm.Console.WaitForAsync("~ # ", ct);
    await vm.Console.SendAsync("ls -l /dev/vsock; /m0/vsock-echo 1234 &\n", ct);
    await vm.Console.WaitForAsync("vsock-echo listening on 1234", ct);
    Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] guest echo server listening");

    await using (var stream = await VsockClient.ConnectAsync(vm.Path("v.sock"), 1234, ct))
    {
        Console.WriteLine($"[{sw.ElapsedMilliseconds} ms] CONNECT 1234 -> OK");
        var payload = new byte[16 << 20];
        Random.Shared.NextBytes(payload);
        var t0 = Stopwatch.StartNew();
        var send = Task.Run(
            async () =>
            {
                for (var off = 0; off < payload.Length; off += 64 * 1024)
                    await stream.WriteAsync(
                        payload.AsMemory(off, Math.Min(64 * 1024, payload.Length - off)),
                        ct
                    );
                // No Shutdown(Send) here: a host half-close reaches the guest as a full close (see decisions.md).
            },
            ct
        );
        var received = new MemoryStream();
        var rbuf = new byte[64 * 1024];
        while (received.Length < payload.Length)
        {
            var n = await stream.ReadAsync(rbuf, ct);
            if (n == 0)
                break;
            received.Write(rbuf, 0, n);
        }
        await send;
        var same = System
            .Security.Cryptography.SHA256.HashData(payload)
            .AsSpan()
            .SequenceEqual(System.Security.Cryptography.SHA256.HashData(received.ToArray()));
        Console.WriteLine(
            $"round trip {payload.Length} bytes -> got {received.Length}, hash match {same}, {t0.ElapsedMilliseconds} ms ({payload.Length * 2 / 1e6 / t0.Elapsed.TotalSeconds:F0} MB/s both ways)"
        );
        if (!same)
            return 1;
    }

    // A port with no listener should be refused, not hang.
    try
    {
        await using var bad = await VsockClient
            .ConnectAsync(vm.Path("v.sock"), 4321, ct)
            .WaitAsync(TimeSpan.FromSeconds(5), ct);
        Console.WriteLine("CONNECT 4321 unexpectedly succeeded");
    }
    catch (Exception e)
    {
        Console.WriteLine($"CONNECT 4321 (no listener): {e.GetType().Name}: {e.Message}");
    }

    await vm.Console.SendAsync("poweroff -f\n", ct);
    await vm.Halted.WaitAsync(TimeSpan.FromSeconds(15), ct);
    await vm.ShutdownAsync(ct);
    Console.WriteLine("--- console tail ---");
    Console.WriteLine(vm.Console.Tail(600));
    return 0;
}

// M0.5: virtio-net + consomme, host port forwarded to a guest web server.
async Task<int> NetTest(CancellationToken ct)
{
    await using var vm = await OpenVmmHost.StartAsync(openvmm, "net", ct);
    var hostPort = FreeTcpPort();

    var config = vm.BaseConfig(
        kernel,
        initrd,
        "console=ttyS0 panic=-1 initcall_blacklist=hv_sock_init"
    );
    config
        .Pcie.RootComplexes[0]
        .RootPorts.Add(
            OpenVmmHost.Port(
                "net",
                new()
                {
                    Net = new()
                    {
                        MacAddress = "02-00-00-00-00-01",
                        Backend = new()
                        {
                            Consomme = new()
                            {
                                Cidr = "192.168.127.0/24",
                                ClientIp = "192.168.127.2",
                                GatewayIp = "192.168.127.1",
                                NetMask = "255.255.255.0",
                                Ports =
                                {
                                    new Vmservice.PortConfig
                                    {
                                        HostPort = (uint)hostPort,
                                        GuestPort = 80,
                                        Protocol = Vmservice.IpProtocol.Tcp,
                                        HostAddress = "127.0.0.1",
                                    },
                                },
                            },
                        },
                    },
                }
            )
        );
    await vm.Client.CreateVMAsync(new() { Config = config }, cancellationToken: ct);
    await vm.ConnectConsoleAsync(ct);
    await vm.Client.ResumeVMAsync(new Empty(), cancellationToken: ct);
    vm.StartWaitVm();
    await vm.Console.WaitForAsync("~ # ", ct);

    await vm.Console.SendAsync(
        "ip link set eth0 up && ip addr add 192.168.127.2/24 dev eth0 && ip route add default via 192.168.127.1 && "
            + "echo nameserver 192.168.127.1 > /etc/resolv.conf && mkdir -p /www && echo hello-from-guest > /www/index.html && "
            + "httpd -p 80 -h /www && echo NET-READY\n",
        ct
    );
    await vm.Console.WaitForAsync("NET-READY", ct);

    var listening = System
        .Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
        .GetActiveTcpListeners()
        .Where(e => e.Port == hostPort)
        .Select(e => e.ToString());
    Console.WriteLine($"host listeners on port {hostPort}: {string.Join(", ", listening)}");

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    var body = await http.GetStringAsync($"http://127.0.0.1:{hostPort}/", ct);
    Console.WriteLine($"GET http://127.0.0.1:{hostPort}/ -> '{body.Trim()}'");

    // Outbound: DNS through consomme, then plain HTTP (busybox wget has no TLS).
    await vm.Console.SendAsync(
        "nslookup example.com 2>&1 | tail -3; wget -q -O - http://example.com/ 2>&1 | head -c 120; echo; echo OUT-DONE\n",
        ct
    );
    await vm.Console.WaitForAsync("OUT-DONE\r\n", ct);

    await vm.Console.SendAsync("poweroff -f\n", ct);
    await vm.Halted.WaitAsync(TimeSpan.FromSeconds(15), ct);
    await vm.ShutdownAsync(ct);
    Console.WriteLine("--- console tail ---");
    Console.WriteLine(vm.Console.Tail(1200));
    return body.Trim() == "hello-from-guest" ? 0 : 1;
}

// M0.6: virtio-fs shares of an NTFS folder, read-write and read-only.
async Task<int> FsTest(CancellationToken ct)
{
    var share = Path.Combine(artifacts, "run", "share");
    if (Directory.Exists(share))
        Directory.Delete(share, recursive: true);
    Directory.CreateDirectory(share);
    File.WriteAllText(Path.Combine(share, "hello.txt"), "hello-from-host\n");
    File.WriteAllText(Path.Combine(share, "ünïcødé-文件.txt"), "unicode\n");

    await using var vm = await OpenVmmHost.StartAsync(openvmm, "fs", ct);
    var config = vm.BaseConfig(
        kernel,
        initrd,
        "console=ttyS0 panic=-1 initcall_blacklist=hv_sock_init"
    );
    config
        .Pcie.RootComplexes[0]
        .RootPorts.Add(
            OpenVmmHost.Port(
                "fs0",
                new()
                {
                    Fs = new()
                    {
                        Tag = "s0",
                        RootPath = share,
                        MountOptions = "metadata",
                    },
                }
            )
        );
    config
        .Pcie.RootComplexes[0]
        .RootPorts.Add(
            OpenVmmHost.Port(
                "fs1",
                new()
                {
                    Fs = new()
                    {
                        Tag = "s1",
                        RootPath = share,
                        MountOptions = "metadata;ro",
                    },
                }
            )
        );
    await vm.Client.CreateVMAsync(new() { Config = config }, cancellationToken: ct);
    await vm.ConnectConsoleAsync(ct);
    await vm.Client.ResumeVMAsync(new Empty(), cancellationToken: ct);
    vm.StartWaitVm();
    await vm.Console.WaitForAsync("~ # ", ct);

    string[] steps =
    [
        "mkdir -p /mnt/rw /mnt/ro && mount -t virtiofs s0 /mnt/rw && mount -t virtiofs s1 /mnt/ro && echo MOUNTED",
        "cat /mnt/rw/hello.txt; ls /mnt/rw",
        "echo written > /mnt/rw/new.txt; echo write rc=$?",
        "chmod 750 /mnt/rw/new.txt; echo chmod rc=$?; stat -c 'mode=%a uid=%u gid=%g' /mnt/rw/new.txt",
        "chown 1000:1000 /mnt/rw/new.txt; echo chown rc=$?; stat -c 'mode=%a uid=%u gid=%g' /mnt/rw/new.txt",
        "ln -s new.txt /mnt/rw/link; echo symlink rc=$?; readlink /mnt/rw/link; cat /mnt/rw/link",
        "ln -s ../../outside /mnt/rw/escape; echo symlink-out rc=$?; readlink /mnt/rw/escape",
        "mkdir /mnt/rw/d && mv /mnt/rw/new.txt /mnt/rw/d/; echo rename rc=$?",
        "mkfifo /mnt/rw/fifo; echo mkfifo rc=$?; ls -la /mnt/rw /mnt/rw/d",
        "cat /mnt/ro/hello.txt; echo x > /mnt/ro/x.txt; echo ro-write rc=$?",
        "mount -o remount,rw /mnt/ro; echo remount rc=$?; echo y > /mnt/ro/y.txt; echo ro-after-remount-write rc=$?",
        "umount /mnt/rw /mnt/ro; echo umount rc=$?",
    ];
    foreach (var step in steps)
    {
        // The quotes keep the marker out of the echoed (and line-wrapped) command.
        await vm.Console.SendAsync(step + "; echo STEP\"\"-END\n", ct);
        await vm.Console.WaitForAsync("STEP-END\r\n", ct);
    }

    await vm.Console.SendAsync("poweroff -f\n", ct);
    await vm.Halted.WaitAsync(TimeSpan.FromSeconds(15), ct);
    await vm.ShutdownAsync(ct);

    Console.WriteLine("--- host view of the share ---");
    foreach (
        var f in new DirectoryInfo(share).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
    )
        Console.WriteLine(
            $"{Path.GetRelativePath(share, f.FullName), -28} attrs={f.Attributes} link={f.LinkTarget ?? "-"}"
        );
    Console.WriteLine(
        $"x.txt exists on host: {File.Exists(Path.Combine(share, "x.txt"))}, y.txt exists on host: {File.Exists(Path.Combine(share, "y.txt"))}"
    );
    Console.WriteLine("--- console ---");
    var tail = vm.Console.Tail(6000);
    Console.WriteLine(
        tail[
            (tail.IndexOf("mkdir -p /mnt/rw", StringComparison.Ordinal) is var i and >= 0 ? i : 0)..
        ]
    );
    return 0;
}

// M0.7: Native AOT Kestrel gRPC server in the guest, called over vsock.
async Task<int> GrpcTest(CancellationToken ct)
{
    var bin = Path.Combine(artifacts, "guest", "M0.GrpcGuest", "M0.GrpcGuest");
    Console.WriteLine($"guest binary: {new FileInfo(bin).Length / 1024.0 / 1024.0:F1} MiB");

    await using var vm = await OpenVmmHost.StartAsync(openvmm, "grpc", ct);
    var initrdPath = vm.Path("initrd");
    Cpio.BuildInitrd(
        initrd,
        initrdPath,
        [new("m0", Cpio.Dir, []), new("m0/grpc-echo", Cpio.Exe, File.ReadAllBytes(bin))]
    );

    var config = vm.BaseConfig(
        kernel,
        initrdPath,
        "console=ttyS0 panic=-1 initcall_blacklist=hv_sock_init"
    );
    config
        .Pcie.RootComplexes[0]
        .RootPorts.Add(
            OpenVmmHost.Port("vsock", new() { Vsock = new() { SocketPath = vm.Path("v.sock") } })
        );
    await vm.Client.CreateVMAsync(new() { Config = config }, cancellationToken: ct);
    await vm.ConnectConsoleAsync(ct);
    var sw = Stopwatch.StartNew();
    await vm.Client.ResumeVMAsync(new Empty(), cancellationToken: ct);
    vm.StartWaitVm();
    await vm.Console.WaitForAsync("~ # ", ct);
    var shellMs = sw.ElapsedMilliseconds;

    var launched = Stopwatch.StartNew();
    await vm.Console.SendAsync("/m0/grpc-echo 1024 &\n", ct);

    using var channel = Grpc.Net.Client.GrpcChannel.ForAddress(
        "http://guest",
        new Grpc.Net.Client.GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, token) =>
                    await VsockClient.ConnectAsync(vm.Path("v.sock"), 1024, token),
            },
            MaxReceiveMessageSize = 8 << 20,
        }
    );
    var client = new M0.Echo.Echo.EchoClient(channel);

    // Poll until the server answers: this is time to first reply.
    M0.Echo.Msg reply;
    while (true)
    {
        try
        {
            reply = await client.SayAsync(
                new() { Text = "hi" },
                deadline: DateTime.UtcNow.AddSeconds(2),
                cancellationToken: ct
            );
            break;
        }
        catch (Grpc.Core.RpcException) when (launched.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(20, ct);
        }
    }
    Console.WriteLine(
        $"shell prompt {shellMs} ms after ResumeVM; first reply '{reply.Text}' {launched.ElapsedMilliseconds} ms after launching the server ({sw.ElapsedMilliseconds} ms after ResumeVM)"
    );

    var t = Stopwatch.StartNew();
    for (var i = 0; i < 200; i++)
        await client.SayAsync(new() { Text = "x" }, cancellationToken: ct);
    Console.WriteLine($"200 sequential unary calls: {t.ElapsedMilliseconds} ms");

    t.Restart();
    await Task.WhenAll(
        Enumerable
            .Range(0, 50)
            .Select(n =>
                client.SayAsync(new() { Text = $"c{n}" }, cancellationToken: ct).ResponseAsync
            )
    );
    Console.WriteLine($"50 concurrent unary calls: {t.ElapsedMilliseconds} ms");

    // Bidi stream: 256 x 64 KiB chunks, hash both sides.
    t.Restart();
    var chunks = Enumerable
        .Range(0, 256)
        .Select(_ =>
        {
            var b = new byte[64 * 1024];
            Random.Shared.NextBytes(b);
            return b;
        })
        .ToArray();
    using var call = client.Chat(cancellationToken: ct);
    var writer = Task.Run(
        async () =>
        {
            foreach (var c in chunks)
                await call.RequestStream.WriteAsync(
                    new() { Data = Google.Protobuf.ByteString.CopyFrom(c) },
                    ct
                );
            await call.RequestStream.CompleteAsync();
        },
        ct
    );
    using var hashIn = System.Security.Cryptography.IncrementalHash.CreateHash(
        System.Security.Cryptography.HashAlgorithmName.SHA256
    );
    using var hashOut = System.Security.Cryptography.IncrementalHash.CreateHash(
        System.Security.Cryptography.HashAlgorithmName.SHA256
    );
    foreach (var c in chunks)
        hashIn.AppendData(c);
    long got = 0;
    while (await call.ResponseStream.MoveNext(ct))
    {
        hashOut.AppendData(call.ResponseStream.Current.Data.Span);
        got += call.ResponseStream.Current.Data.Length;
    }
    await writer;
    var ok = hashIn.GetHashAndReset().AsSpan().SequenceEqual(hashOut.GetHashAndReset());
    Console.WriteLine(
        $"bidi stream 16 MiB: got {got} bytes, hash match {ok}, {t.ElapsedMilliseconds} ms"
    );

    await vm.Console.SendAsync(
        "ps | grep grpc-echo | grep -v grep; grep VmRSS /proc/$(pidof grpc-echo)/status; poweroff -f\n",
        ct
    );
    await vm.Halted.WaitAsync(TimeSpan.FromSeconds(15), ct);
    await vm.ShutdownAsync(ct);
    var tail = vm.Console.Tail(3000);
    Console.WriteLine("--- console ---");
    Console.WriteLine(
        tail[
            (tail.IndexOf("/m0/grpc-echo", StringComparison.Ordinal) is var at and >= 0 ? at : 0)..
        ]
    );
    return ok ? 0 : 1;
}

static int FreeTcpPort()
{
    var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    l.Start();
    var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SPEC.md")))
        dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
}
