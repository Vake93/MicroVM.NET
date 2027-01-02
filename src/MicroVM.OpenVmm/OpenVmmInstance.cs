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
    private const int TailBytes = 64 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShutdownStepTimeout = TimeSpan.FromSeconds(5);

    private readonly string _dir;
    private readonly TailBuffer _console = new(TailBytes);
    private readonly TailBuffer _vmmLog = new(TailBytes);

    /// <summary>openvmm closes its standard output once its management socket is open. So does its exit.</summary>
    private readonly TaskCompletionSource _outputClosed = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _halted = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _consoleWrite = new(1, 1);

    /// <summary>
    /// macOS refuses a connection when 128 others wait for openvmm to accept them. Not disposed, as a connect can outlast
    /// this object.
    /// </summary>
    private readonly SemaphoreSlim _handshakes = new(100);
    private readonly string _nicId = Guid.NewGuid().ToString();
    private Process? _process;
    private GrpcChannel? _channel;
    private VM.VMClient? _client;
    private Stream? _consoleStream;
    private Task? _consoleReader;
    private int _disposed;

    private OpenVmmInstance(string dir) => _dir = dir;

    public event Action<ReadOnlyMemory<byte>>? ConsoleOutput;

    public Task Halted => _halted.Task;

    public bool Ended { get; private set; }

    /// <summary>The VM's private directory, for tests.</summary>
    public string RunFolder => _dir;

    private Process StartedProcess =>
        _process ?? throw new InvalidOperationException("openvmm has not been started.");

    private VM.VMClient Client =>
        _client ?? throw new InvalidOperationException("Not connected to openvmm.");

    public static async Task<OpenVmmInstance> CreateAsync(
        IHostPlatform host,
        string openVmmPath,
        Task<VmSpec> spec,
        string? tempDiskPath,
        CancellationToken ct
    )
    {
        RequireFile("openvmm", openVmmPath);
        OpenVmmInstance vm = new(host.CreatePrivateDirectory());
        try
        {
            vm.StartProcess(host, openVmmPath, tempDiskPath);
            vm.OpenChannel();
            await vm.WaitUntilReadyAsync(ct).ConfigureAwait(false);
            VmSpec ready = await spec.WaitAsync(ct).ConfigureAwait(false);
            RequireFile("kernel", ready.KernelPath);
            RequireFile("initrd", ready.InitrdPath);
            RequireFile("image disk", ready.RootDiskPath);
            await vm.CreateVmAsync(ready, host, ct).ConfigureAwait(false);
            await vm.ConnectConsoleAsync(ct).ConfigureAwait(false);
            return vm;
        }
        catch
        {
            await vm.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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
        await _handshakes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return await HybridVsock
                .ConnectAsync(SocketPath(OpenVmmConfig.VsockSocket), port, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _handshakes.Release();
        }
    }

    public async Task<Stream> AcceptVsockAsync(uint port, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return await HybridVsock
            .AcceptAsync(SocketPath(OpenVmmConfig.VsockSocket), port, ct)
            .ConfigureAwait(false);
    }

    public async Task WriteConsoleAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        Stream s = _consoleStream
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

    /// <summary>Tear down the VM, quit openvmm (killing it if needed) and delete the directory. Never throws.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            // Until openvmm listens, it has no VM and can't be asked to quit.
            bool listens = _outputClosed.Task.IsCompleted;
            if (listens && _client is not null && _process is { HasExited: false })
                await TeardownAndQuitAsync().ConfigureAwait(false);
            if (_process is not null)
                await EndProcessAsync(_process, waitFirst: listens).ConfigureAwait(false);
            Ended = _process is null or { HasExited: true };
        }
        catch (Exception e)
        {
            _vmmLog.AppendLine($"[microvm] shutdown error: {e.Message}");
        }
        finally
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
            await CloseConsoleAsync().ConfigureAwait(false);
            _channel?.Dispose();
            _process?.Dispose();
            _halted.TrySetResult();
            await DeleteDirectoryAsync().ConfigureAwait(false);
            _lifetime.Dispose();
            _consoleWrite.Dispose();
        }
    }

    private static void RequireFile(string what, string? path)
    {
        if (path is not null && !File.Exists(path))
            throw new FileNotFoundException($"The {what} file '{path}' does not exist.", path);
    }

    private static async ValueTask<Stream> ConnectUnixSocketAsync(string path, CancellationToken ct)
    {
        Socket s = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await s.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
        }
        catch
        {
            s.Dispose();
            throw;
        }
        return new NetworkStream(s, ownsSocket: true);
    }

    private static DateTime Deadline() => DateTime.UtcNow.Add(RpcTimeout);

    /// <summary>gRPC reports the caller's cancellation as an RpcException; callers expect OperationCanceledException.</summary>
    private static OperationCanceledException Cancelled(RpcException e, CancellationToken ct) =>
        new(e.Status.Detail, e, ct);

    /// <summary>Kills the process, unless <paramref name="waitFirst"/> is set and it exits by itself in time.</summary>
    private static async Task EndProcessAsync(Process process, bool waitFirst)
    {
        if (waitFirst)
        {
            await WaitForExitBrieflyAsync(process).ConfigureAwait(false);
            if (process.HasExited)
                return;
        }
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        await WaitForExitBrieflyAsync(process).ConfigureAwait(false);
    }

    /// <summary>Waits at most one shutdown step; the process may still be running afterwards.</summary>
    private static async Task WaitForExitBrieflyAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(ShutdownStepTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
    }

    private string SocketPath(string name) => Path.Combine(_dir, name);

    private void StartProcess(IHostPlatform host, string openVmmPath, string? tempDiskPath)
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
        psi.ArgumentList.Add($"path={SocketPath(OpenVmmConfig.ManagementSocket)},transport=grpc");
        psi.ArgumentList.Add("--quit-on-stdin-eof");
        Process p;
        try
        {
            p = host.StartContained(psi, tempDiskPath);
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
            if (e.Data is null)
                _outputClosed.TrySetResult();
            else
                _vmmLog.AppendLine(e.Data);
        };
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        _ = p.WaitForExitAsync(CancellationToken.None)
            .ContinueWith(_ => _halted.TrySetResult(), TaskScheduler.Default);
    }

    /// <summary>The gRPC client for the management socket. It connects on the first call.</summary>
    private void OpenChannel()
    {
        string mgmt = SocketPath(OpenVmmConfig.ManagementSocket);
        _channel = GrpcChannel.ForAddress(
            "http://openvmm",
            new GrpcChannelOptions
            {
                HttpHandler = new SocketsHttpHandler
                {
                    UseProxy = false, // HTTP_PROXY would apply to this socket too, and gRPC can't go through a proxy
                    ConnectCallback = (_, token) => ConnectUnixSocketAsync(mgmt, token),
                },
            }
        );
        _client = new VM.VMClient(_channel);
    }

    private async Task WaitUntilReadyAsync(CancellationToken ct)
    {
        try
        {
            await _outputClosed.Task.WaitAsync(ConnectTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw Failure(
                $"openvmm did not open its management socket within {ConnectTimeout.TotalSeconds:F0} s."
            );
        }
        try
        {
            await Client
                .CapabilitiesVMAsync(new Empty(), deadline: Deadline(), cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (RpcException e) when (!ct.IsCancellationRequested)
        {
            await WaitForExitBrieflyAsync(StartedProcess).ConfigureAwait(false);
            throw Failure(
                StartedProcess.HasExited
                    ? $"openvmm exited with code {StartedProcess.ExitCode} before it was ready."
                    : $"openvmm did not answer on its management socket: {e.Status.Detail}",
                e
            );
        }
        catch (RpcException e)
        {
            throw Cancelled(e, ct);
        }
    }

    private Task CreateVmAsync(VmSpec spec, IHostPlatform host, CancellationToken ct) =>
        CallAsync(
            "CreateVM",
            c =>
                c.CreateVMAsync(
                    new CreateVMRequest
                    {
                        Config = OpenVmmConfig.Build(spec, host, _dir, _nicId),
                        LogId = spec.LogId,
                    },
                    deadline: Deadline(),
                    cancellationToken: ct
                ),
            ct
        );

    private async Task ConnectConsoleAsync(CancellationToken ct)
    {
        try
        {
            _consoleStream = await ConnectUnixSocketAsync(
                    SocketPath(OpenVmmConfig.ConsoleSocket),
                    ct
                )
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            throw Failure($"Could not connect to the VM's serial console: {e.Message}", e);
        }
        _consoleReader = Task.Run(() => ReadConsoleAsync(_consoleStream, _lifetime.Token));
    }

    private async Task ReadConsoleAsync(Stream stream, CancellationToken ct)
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

    private async Task WaitVmAsync()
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
            )
        {
            // The caller only sees that the VM has ended. Disposing the VM ends this call too, which is no failure.
            if (_disposed == 0)
                Trace.TraceWarning(
                    $"microvm: {WithVmmLog($"lost the connection to openvmm: {e.Message}")}"
                );
        }
        _halted.TrySetResult();
    }

    private async Task CallAsync(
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

    private VmBackendException Failure(string message, Exception? inner = null) =>
        new(WithVmmLog(message), ReadConsoleTail(), inner);

    private string WithVmmLog(string message)
    {
        string log = ReadVmmLog().TrimEnd();
        string lastLines = string.Join('\n', log.Split('\n').TakeLast(15));
        return lastLines.Length == 0
            ? message
            : $"{message}\nopenvmm log (last lines):\n{lastLines}";
    }

    private async Task TeardownAndQuitAsync()
    {
        await TryRpcAsync(c =>
                c.TeardownVMAsync(new Empty(), deadline: DateTime.UtcNow.Add(ShutdownStepTimeout))
            )
            .ConfigureAwait(false);
        await TryRpcAsync(c =>
                c.QuitAsync(new Empty(), deadline: DateTime.UtcNow.Add(ShutdownStepTimeout))
            )
            .ConfigureAwait(false);
    }

    private async Task CloseConsoleAsync()
    {
        _consoleStream?.Dispose();
        if (_consoleReader is not null)
            try
            {
                await _consoleReader.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
    }

    private async Task TryRpcAsync(Func<VM.VMClient, AsyncUnaryCall<Empty>> call)
    {
        try
        {
            await call(Client).ConfigureAwait(false);
        }
        catch (RpcException)
        { /* the VM may already be gone, or the server drops the connection as it quits */
        }
    }

    private async Task DeleteDirectoryAsync()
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
