using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using MicroVM.Hosting;
using Vmservice;

namespace MicroVM.OpenVmm;

/// <summary>One VM: one openvmm process, its private directory, gRPC channel and serial console.</summary>
internal sealed class OpenVmmInstance : IVmInstance
{
    const int TailBytes = 64 * 1024;
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan ShutdownStepTimeout = TimeSpan.FromSeconds(5);

    readonly string _dir;
    readonly TailBuffer _console = new(TailBytes);
    readonly TailBuffer _vmmLog = new(TailBytes);
    readonly TaskCompletionSource _halted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource _lifetime = new();
    readonly SemaphoreSlim _consoleWrite = new(1, 1);
    Process? _process;
    GrpcChannel? _channel;
    VM.VMClient? _client;
    readonly string _nicId = Guid.NewGuid().ToString();

    NetworkStream? _consoleStream;
    Task? _consoleReader;

    Process Started =>
        _process ?? throw new InvalidOperationException("openvmm has not been started.");
    VM.VMClient Client =>
        _client ?? throw new InvalidOperationException("Not connected to openvmm.");
    int _disposed;

    public event Action<ReadOnlyMemory<byte>>? ConsoleOutput;

    public Task Halted => _halted.Task;

    OpenVmmInstance(string dir) => _dir = dir;

    string SocketPath(string name) => Path.Combine(_dir, name);

    public static async Task<OpenVmmInstance> CreateAsync(
        IHostPlatform host,
        string openVmmPath,
        VmSpec spec,
        CancellationToken ct
    )
    {
        foreach (
            (string? what, string? path) in new[]
            {
                ("openvmm", openVmmPath),
                ("kernel", spec.KernelPath),
                ("initrd", spec.InitrdPath),
                ("image disk", spec.RootDiskPath),
            }
        )
            if (path is not null && !File.Exists(path))
                throw new FileNotFoundException($"The {what} file '{path}' does not exist.", path);

        OpenVmmInstance vm = new(host.CreatePrivateDirectory());
        try
        {
            vm.StartProcess(host, openVmmPath);
            await vm.ConnectAsync(ct).ConfigureAwait(false);
            await vm.CallAsync(
                    "CreateVM",
                    c =>
                        c.CreateVMAsync(
                            new CreateVMRequest
                            {
                                Config = vm.BuildConfig(spec, host),
                                LogId = spec.LogId,
                            },
                            deadline: Deadline(),
                            cancellationToken: ct
                        ),
                    ct
                )
                .ConfigureAwait(false);
            await vm.ConnectConsoleAsync(ct).ConfigureAwait(false);
            return vm;
        }
        catch
        {
            await vm.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    void StartProcess(IHostPlatform host, string openVmmPath)
    {
        ProcessStartInfo psi = new(openVmmPath)
        {
            // A pipe only this process holds and never writes to: it reaches end of file when this process ends,
            // however it ends, and --quit-on-stdin-eof (our patch 0002) then tears the VM down.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _dir,
        };
        psi.ArgumentList.Add("--rpc");
        psi.ArgumentList.Add($"path={SocketPath("m.sock")},transport=grpc");
        psi.ArgumentList.Add("--quit-on-stdin-eof");
        Process p;
        try
        {
            p = host.StartContained(psi);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw Failure($"openvmm could not be started: {e.Message}", e);
        }
        _process = p;
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                _vmmLog.AppendLine(e.Data);
        };
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                _vmmLog.AppendLine(e.Data);
        };
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        _ = p.WaitForExitAsync(CancellationToken.None)
            .ContinueWith(_ => _halted.TrySetResult(), TaskScheduler.Default);
    }

    async Task ConnectAsync(CancellationToken ct)
    {
        string mgmt = SocketPath("m.sock");
        _channel = GrpcChannel.ForAddress(
            "http://openvmm",
            new GrpcChannelOptions
            {
                HttpHandler = new SocketsHttpHandler
                {
                    ConnectCallback = async (_, token) =>
                    {
                        Socket s = new(
                            AddressFamily.Unix,
                            SocketType.Stream,
                            ProtocolType.Unspecified
                        );
                        try
                        {
                            await s.ConnectAsync(new UnixDomainSocketEndPoint(mgmt), token)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            s.Dispose();
                            throw;
                        }
                        return new NetworkStream(s, ownsSocket: true);
                    },
                },
            }
        );
        _client = new VM.VMClient(_channel);

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        while (true)
        {
            if (Started.HasExited)
                throw Failure($"openvmm exited with code {Started.ExitCode} before it was ready.");
            try
            {
                await _client
                    .CapabilitiesVMAsync(
                        new Empty(),
                        deadline: DateTime.UtcNow.AddSeconds(2),
                        cancellationToken: timeout.Token
                    )
                    .ConfigureAwait(false);
                return;
            }
            catch (RpcException e)
                when (e.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded)
            {
                try
                {
                    await Task.Delay(25, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw Failure(
                        $"openvmm did not answer on its management socket within {ConnectTimeout.TotalSeconds:F0} s."
                    );
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw Failure(
                    $"openvmm did not answer on its management socket within {ConnectTimeout.TotalSeconds:F0} s."
                );
            }
            catch (RpcException e) when (timeout.IsCancellationRequested)
            {
                if (ct.IsCancellationRequested)
                    throw Cancelled(e, ct);
                throw Failure(
                    $"openvmm did not answer on its management socket within {ConnectTimeout.TotalSeconds:F0} s.",
                    e
                );
            }
        }
    }

    VMConfig BuildConfig(VmSpec spec, IHostPlatform host)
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
                new VirtioDevice { Vsock = new VirtioVsock { SocketPath = SocketPath("v.sock") } }
            )
        );
        rc.RootPorts.Add(Port("rng", new VirtioDevice { Rng = new VirtioRng() }));
        // The image disk. read_only makes OpenVMM open the file read-only and refuse guest writes, so VMs can share
        // one cached image.
        if (spec.RootDiskPath is { } disk)
            rc.RootPorts.Add(
                Port(
                    "blk",
                    new VirtioDevice
                    {
                        Blk = new VirtioBlk
                        {
                            Backend = new DiskBackend { File = new FileDisk { Path = disk } },
                            ReadOnly = true,
                            Serial = VmSpec.RootDiskSerial,
                        },
                    }
                )
            );
        if (spec.Network is { } network)
            rc.RootPorts.Add(Port("net", new VirtioDevice { Net = BuildNic(network, _nicId) }));
        // One virtio-fs device per share (SPEC section 10). "ro" makes OpenVMM refuse writes itself, so a guest
        // remounting read-write still can't change anything.
        for (int i = 0; i < spec.Shares.Count; i++)
        {
            VmShare share = spec.Shares[i];
            rc.RootPorts.Add(
                Port(
                    $"fs{i}",
                    new VirtioDevice
                    {
                        Fs = new VirtioFs
                        {
                            Tag = share.Tag,
                            RootPath = host.GetShareRootForVmm(share.HostPath),
                            MountOptions = host.GetShareMountOptions(
                                share.HostPath,
                                share.ReadOnly
                            ),
                        },
                    }
                )
            );
        }

        // One bus behind each root port, and bus 0. The guest kernel probes every declared bus, and each probe leaves
        // the VM.
        rc.EndBus = (uint)rc.RootPorts.Count;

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
                    new SerialConfig.Types.Config { Port = 0, SocketPath = SocketPath("c.sock") },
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

    /// <summary>virtio-net with consomme, OpenVMM's user-mode NAT. Addresses are explicit (SPEC section 9).</summary>
    static VirtioNet BuildNic(VmNetwork network, string nicId)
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
                    Protocol = p.Protocol == VmProtocol.Udp ? IpProtocol.Udp : IpProtocol.Tcp,
                    // Always explicit: an empty address binds every interface (SPEC D11).
                    HostAddress = p.HostAddress.ToString(),
                }
            );
        return new VirtioNet
        {
            MacAddress = "02-00-00-00-00-01", // locally administered; each VM has its own NAT
            // Lets ModifyResource reach this NIC (our OpenVMM patch 0001).
            NicId = nicId,
            Backend = new NicBackend { Consomme = consomme },
        };
    }

    static PciePort Port(string name, VirtioDevice device) =>
        new()
        {
            Name = name,
            Attached = new PcieAttachment { Device = new PcieDeviceKind { Virtio = device } },
        };

    async Task ConnectConsoleAsync(CancellationToken ct)
    {
        Socket s = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await s.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath("c.sock")), ct)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            s.Dispose();
            throw Failure($"Could not connect to the VM's serial console: {e.Message}", e);
        }
        _consoleStream = new NetworkStream(s, ownsSocket: true);
        _consoleReader = Task.Run(() => ReadConsoleAsync(_consoleStream, _lifetime.Token));
    }

    async Task ReadConsoleAsync(Stream stream, CancellationToken ct)
    {
        byte[] buf = new byte[8192];
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                _console.Append(buf.AsSpan(0, n));
                try
                {
                    ConsoleOutput?.Invoke(buf.AsMemory(0, n));
                }
                catch (Exception e)
                {
                    _vmmLog.AppendLine($"[microvm] console listener failed: {e.Message}");
                }
            }
        }
        catch (Exception e)
            when (e
                    is IOException
                        or OperationCanceledException
                        or ObjectDisposedException
                        or SocketException
            ) { }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await CallAsync(
                "ResumeVM",
                c => c.ResumeVMAsync(new Empty(), deadline: Deadline(), cancellationToken: ct),
                ct
            )
            .ConfigureAwait(false);
        _ = WaitVmAsync();
    }

    async Task WaitVmAsync()
    {
        try
        {
            await Client
                .WaitVMAsync(new Empty(), cancellationToken: _lifetime.Token)
                .ConfigureAwait(false);
        }
        catch (Exception e)
            when (e
                    is RpcException
                        or OperationCanceledException
                        or ObjectDisposedException
                        or IOException
            ) { }
        _halted.TrySetResult();
    }

    public async Task<IPAddress> MapHostAddressAsync(IPAddress hostAddress, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ModifyResourceRequest request = new()
        {
            Type = ModifyType.Update,
            NicConfig = new NICConfig
            {
                NicId = _nicId,
                Consomme = new ConsommeBackend
                {
                    CreateVirtualAddress = new CreateVirtualAddressRequest
                    {
                        Destination = hostAddress.ToString(),
                    },
                },
            },
        };
        ModifyResourceResponse response;
        try
        {
            // No deadline: consomme answers once the guest starts the device. The caller's token bounds the wait.
            response = await Client
                .ModifyResourceAsync(request, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (RpcException e) when (!ct.IsCancellationRequested)
        {
            throw Failure(
                $"OpenVMM could not map a guest address to the host's {hostAddress}: {e.Status.Detail}",
                e
            );
        }
        catch (RpcException e)
        {
            throw Cancelled(e, ct);
        }
        return IPAddress.TryParse(response.VirtualAddress?.VirtualAddress, out IPAddress? address)
            ? address
            : throw Failure(
                $"OpenVMM returned no usable address for the host's {hostAddress} ('{response.VirtualAddress?.VirtualAddress}')."
            );
    }

    public async Task<Stream> ConnectVsockAsync(uint port, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return await HybridVsock.ConnectAsync(SocketPath("v.sock"), port, ct).ConfigureAwait(false);
    }

    public async Task WriteConsoleAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        NetworkStream s = _consoleStream
            ?? throw new InvalidOperationException("The console is not connected.");
        await _consoleWrite.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await s.WriteAsync(data, ct).ConfigureAwait(false);
        }
        finally
        {
            _consoleWrite.Release();
        }
    }

    public string ReadConsoleTail() => _console.ToString();

    public string ReadVmmLog() => _vmmLog.ToString();

    static DateTime Deadline() => DateTime.UtcNow.Add(RpcTimeout);

    async Task CallAsync(
        string name,
        Func<VM.VMClient, AsyncUnaryCall<Empty>> call,
        CancellationToken ct
    )
    {
        try
        {
            await call(Client).ConfigureAwait(false);
        }
        catch (RpcException e) when (!ct.IsCancellationRequested)
        {
            // A client-side failure (deadline, lost connection) has no detail: name the status code instead.
            string reason = e.Status.Detail is { Length: > 0 } detail
                ? detail
                : $"gRPC status {e.StatusCode} with no detail (the call's deadline is {RpcTimeout.TotalSeconds:0} s)";
            throw Failure($"OpenVMM {name} failed: {reason}", e);
        }
        catch (RpcException e)
        {
            throw Cancelled(e, ct);
        }
    }

    /// <summary>gRPC reports the caller's cancellation as an RpcException; callers expect OperationCanceledException.</summary>
    static OperationCanceledException Cancelled(RpcException e, CancellationToken ct) =>
        new(e.Status.Detail, e, ct);

    VmBackendException Failure(string message, Exception? inner = null)
    {
        string log = ReadVmmLog().TrimEnd();
        string lastLines = string.Join('\n', log.Split('\n').TakeLast(15));
        return new VmBackendException(
            lastLines.Length == 0 ? message : $"{message}\nopenvmm log (last lines):\n{lastLines}",
            ReadConsoleTail(),
            inner
        );
    }

    /// <summary>Tear down the VM, quit openvmm (killing it if needed) and delete the directory. Never throws.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            if (_client is not null && _process is { HasExited: false })
            {
                await TryRpcAsync(c =>
                        c.TeardownVMAsync(
                            new Empty(),
                            deadline: DateTime.UtcNow.Add(ShutdownStepTimeout)
                        )
                    )
                    .ConfigureAwait(false);
                await TryRpcAsync(c =>
                        c.QuitAsync(new Empty(), deadline: DateTime.UtcNow.Add(ShutdownStepTimeout))
                    )
                    .ConfigureAwait(false);
            }
            if (_process is not null)
            {
                try
                {
                    await _process
                        .WaitForExitAsync()
                        .WaitAsync(ShutdownStepTimeout)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException) { }
                if (!_process.HasExited)
                {
                    try
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException) { }
                    try
                    {
                        await _process
                            .WaitForExitAsync()
                            .WaitAsync(ShutdownStepTimeout)
                            .ConfigureAwait(false);
                    }
                    catch (TimeoutException) { }
                }
            }
        }
        catch (Exception e)
        {
            _vmmLog.AppendLine($"[microvm] shutdown error: {e.Message}");
        }
        finally
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            _consoleStream?.Dispose();
            if (_consoleReader is not null)
                try
                {
                    await _consoleReader.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
            _channel?.Dispose();
            _process?.Dispose();
            _halted.TrySetResult();
            await DeleteDirectoryAsync().ConfigureAwait(false);
            _lifetime.Dispose();
            _consoleWrite.Dispose();
        }
    }

    async Task TryRpcAsync(Func<VM.VMClient, AsyncUnaryCall<Empty>> call)
    {
        try
        {
            await call(Client).ConfigureAwait(false);
        }
        catch (RpcException)
        { /* the VM may already be gone, or the server drops the connection as it quits */
        }
    }

    async Task DeleteDirectoryAsync()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(_dir))
                    Directory.Delete(_dir, recursive: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100).ConfigureAwait(false); // a handle may still be closing
            }
        }
        _vmmLog.AppendLine($"[microvm] could not delete {_dir}");
    }
}
