using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using MicroVM.Agent;

namespace MicroVM;

/// <summary>A started VM: the backend instance, the agent connection and the main process. See SPEC section 5, Behaviour.</summary>
internal sealed class RunningVm : LinuxVm
{
    /// <summary>Per stream, for <see cref="ExecAsync(ExecOptions, CancellationToken)"/>.</summary>
    public const int MaxCapturedOutput = 16 * 1024 * 1024;
    static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    static readonly TimeSpan ConfigureAttemptTimeout = TimeSpan.FromSeconds(5);
    static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(2);
    static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(10);

    /// <summary>With NetworkAccess Local or Full, this name in the guest's /etc/hosts reaches the host's 127.0.0.1.</summary>
    internal const string HostLoopbackName = "host.vm.internal";

    readonly IVmInstance _vm;
    readonly LinuxVmOptions _options;
    readonly ImageRuntimeConfig? _image;
    readonly VmNetwork? _network;
    readonly SharePlan.Planned _shares;
    readonly IReadOnlyList<PortForward> _ports;
    readonly CancellationTokenSource _gone = new();
    readonly SemaphoreSlim _stopLock = new(1, 1);
    AgentProcess? _main;
    volatile bool _stopRequested;
    volatile VmState _state = VmState.Running;
    int _disposed;

    RunningVm(
        IVmInstance vm,
        LinuxVmOptions options,
        ImageRuntimeConfig? image,
        VmNetwork? network,
        SharePlan.Planned shares
    )
    {
        _vm = vm;
        _options = options;
        _image = image;
        _network = network;
        _shares = shares;
        // Host port 0 resolved to the port actually forwarded.
        _ports = network
            ?.Ports.Select(p => new PortForward(p.HostPort, p.GuestPort)
            {
                Protocol = p.Protocol == VmProtocol.Udp ? PortProtocol.Udp : PortProtocol.Tcp,
                HostAddress = p.HostAddress,
            })
            .ToArray()
            ?? [];
        _ = vm.Halted.ContinueWith(
            _ => OnHalted(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>Cancelled when the VM halts, for whatever reason.</summary>
    internal CancellationToken Gone => _gone.Token;

    public override VmState State => _state;
    public override IReadOnlyList<PortForward> Ports => _ports;
    public override VmProcess? MainProcess => _main;

    internal static async Task<LinuxVm> BootNewAsync(LinuxVmOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        (
            PreparedImage? prepared,
            IVmInstance? instance,
            VmNetwork? network,
            SharePlan.Planned? shares
        ) = await VmBoot.CreateAsync(options, [], ct).ConfigureAwait(false);
        ImageRuntimeConfig? image = prepared.Image.Config.Config;
        RunningVm vm = new(instance, options, image, network, shares);
        try
        {
            await vm.BootAsync(ExecRequests.ForMain(image, options), ct).ConfigureAwait(false);
            return vm;
        }
        catch
        {
            await vm.TearDownAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A guest-subnet address for the host's 127.0.0.1 (SPEC section 9, NetworkAccess Local and Full).</summary>
    async Task<IPAddress> MapHostLoopbackAsync(CancellationToken ct, CancellationToken timeout)
    {
        try
        {
            return await _vm.MapHostAddressAsync(IPAddress.Loopback, timeout).ConfigureAwait(false);
        }
        catch (VmBackendException e)
        {
            throw new VmFailedException(e.Message, e.ConsoleTail);
        }
        catch (Exception e)
            when (e is OperationCanceledException or RpcException && !ct.IsCancellationRequested)
        {
            throw new VmFailedException(
                _gone.IsCancellationRequested
                    ? "The VM stopped before its network device started."
                    : $"The guest's network device did not start within {_options.StartTimeout.TotalSeconds:F0} s (StartTimeout).",
                _vm.ReadConsoleTail()
            );
        }
    }

    async Task BootAsync(ExecStart? mainStart, CancellationToken ct)
    {
        try
        {
            await _vm.StartAsync(ct).ConfigureAwait(false);
        }
        catch (VmBackendException e)
        {
            throw new VmFailedException(e.Message, e.ConsoleTail);
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            _gone.Token
        );
        timeout.CancelAfter(_options.StartTimeout);
        Network? guestNetwork = null;
        if (_network is { } network)
        {
            List<HostEntry> extraHosts = [];
            if (network.AllowHostAccess)
                extraHosts.Add(
                    new HostEntry(
                        HostLoopbackName,
                        (
                            await MapHostLoopbackAsync(ct, timeout.Token).ConfigureAwait(false)
                        ).ToString()
                    )
                );
            guestNetwork = new Network(
                $"{network.GuestAddress}/{network.Subnet.PrefixLength}",
                network.Gateway.ToString(),
                [network.Dns.ToString()],
                extraHosts
            );
        }
        ReadOnlyMemory<byte> request = new ConfigureRequest(
            AgentProtocol.Version,
            (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks * 100,
            "vm-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)),
            guestNetwork,
            _shares.Mounts,
            _options.NestedVirtualization
        ).Encode();

        ConfigureResponse response;
        while (true)
        {
            try
            {
                using CancellationTokenSource attempt =
                    CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                attempt.CancelAfter(ConfigureAttemptTimeout);
                Frame reply = await CallAsync(request, FrameType.Configured, attempt.Token)
                    .ConfigureAwait(false);
                response = ConfigureResponse.Decode(reply.Payload);
                break;
            }
            catch (Exception e)
                when (e is IOException or OperationCanceledException
                    && !timeout.IsCancellationRequested
                )
            {
                // The agent isn't listening yet. It runs Configure once, so a retry after a late reply is safe.
                try
                {
                    await Task.Delay(20, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
            }
            catch (Exception e)
                when (e is IOException or OperationCanceledException
                    && timeout.IsCancellationRequested
                )
            {
                ct.ThrowIfCancellationRequested();
                if (_gone.IsCancellationRequested)
                    throw new VmFailedException(
                        "The VM stopped before its agent was ready.",
                        _vm.ReadConsoleTail()
                    );
                throw new VmFailedException(
                    $"The guest agent did not answer within {_options.StartTimeout.TotalSeconds:F0} s (StartTimeout).",
                    _vm.ReadConsoleTail()
                );
            }
            catch (AgentException e)
            {
                throw new VmFailedException(
                    $"The guest agent rejected its configuration: {e.Message}",
                    _vm.ReadConsoleTail()
                );
            }
            catch (InvalidDataException e)
            {
                throw new VmFailedException(
                    $"The guest agent's reply was not understood ({e.Message}). Use the runtime files from the same release.",
                    _vm.ReadConsoleTail()
                );
            }
        }
        if (response.ProtocolVersion != AgentProtocol.Version)
            throw new VmFailedException(
                $"The guest agent speaks protocol {response.ProtocolVersion}, the library {AgentProtocol.Version}. Use the runtime files from the same release.",
                _vm.ReadConsoleTail()
            );

        if (mainStart is null)
            return;
        try
        {
            _main = await AgentProcess
                .StartAsync(this, mainStart, dropUnreadOutput: true, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw _gone.IsCancellationRequested
                ? new VmFailedException(
                    "The VM stopped before its main process started.",
                    _vm.ReadConsoleTail()
                )
                : new VmFailedException(
                    $"The guest agent did not start the image's main process within {_options.StartTimeout.TotalSeconds:F0} s (StartTimeout).",
                    _vm.ReadConsoleTail()
                );
        }
    }

    public override Task<ExecResult> ExecAsync(
        IReadOnlyList<string> command,
        CancellationToken ct = default
    ) => ExecAsync(new ExecOptions { Command = command }, ct);

    public override async Task<ExecResult> ExecAsync(
        ExecOptions options,
        CancellationToken ct = default
    )
    {
        AgentProcess p = (AgentProcess)await StartProcessAsync(options, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable pScope = p.ConfigureAwait(false);
        await p.CloseStdinAsync().ConfigureAwait(false);
        using CancellationTokenSource tooBig = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<string> stdout = CaptureAsync(p.StandardOutput, "standard output", tooBig);
        Task<string> stderr = CaptureAsync(p.StandardError, "standard error", tooBig);
        Task<int> exit = p.WaitForExitAsync(tooBig.Token);
        try
        {
            await Task.WhenAll(stdout, stderr, exit).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // One of the streams went over the cap; that task holds the real exception.
            await (stdout.IsFaulted ? stdout : stderr).ConfigureAwait(false);
            throw;
        }
        // Disposing p (await using) kills the process group if it is still running, including on cancellation.
        return new ExecResult(
            await exit.ConfigureAwait(false),
            await stdout.ConfigureAwait(false),
            await stderr.ConfigureAwait(false)
        );
    }

    static async Task<string> CaptureAsync(
        Stream from,
        string name,
        CancellationTokenSource onTooBig
    )
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[64 * 1024];
        int n;
        while ((n = await from.ReadAsync(chunk, onTooBig.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + n > MaxCapturedOutput)
            {
                await onTooBig.CancelAsync().ConfigureAwait(false);
                throw new LinuxVmException(
                    $"The command wrote more than {MaxCapturedOutput / (1024 * 1024)} MiB to {name}, so it was killed. Use StartProcessAsync to stream large output."
                );
            }
            buffer.Write(chunk, 0, n);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public override async Task<VmProcess> StartProcessAsync(
        ExecOptions options,
        CancellationToken ct = default
    )
    {
        ExecStart start = ExecRequests.ForExec(_image, _options, options);
        ThrowIfNotRunning();
        return await AgentProcess
            .StartAsync(this, start, dropUnreadOutput: false, ct)
            .ConfigureAwait(false);
    }

    /// <summary>A new connection to the agent, for one call. A failure is reported as <see cref="FailureAsync"/> does.</summary>
    internal async Task<FrameStream> ConnectAgentAsync(CancellationToken ct)
    {
        try
        {
            return new FrameStream(
                await _vm.ConnectVsockAsync(AgentProtocol.VsockPort, ct).ConfigureAwait(false)
            );
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            throw await FailureAsync(e).ConfigureAwait(false);
        }
    }

    /// <summary>One request frame, one reply frame of type <paramref name="expected"/>, on a connection of its own.</summary>
    async Task<Frame> CallAsync(
        ReadOnlyMemory<byte> request,
        FrameType expected,
        CancellationToken ct
    )
    {
        FrameStream frames = new(
            await _vm.ConnectVsockAsync(AgentProtocol.VsockPort, ct).ConfigureAwait(false)
        );
        await using ConfiguredAsyncDisposable framesScope = frames.ConfigureAwait(false);
        await frames.WriteAsync(request, ct).ConfigureAwait(false);
        Frame reply = await frames.ReadAsync(ct).ConfigureAwait(false)
            ?? throw new IOException("The guest agent closed the connection without replying.");
        if (reply.Type == FrameType.Error)
            throw new AgentException(Frames.ReadError(reply.Payload));
        if (reply.Type != expected)
            throw new InvalidDataException(
                $"The guest agent replied with frame type {reply.Type}, not {expected}."
            );
        return reply;
    }

    void ThrowIfNotRunning()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        switch (_state)
        {
            case VmState.Crashed:
                throw new VmFailedException("The VM stopped unexpectedly.", _vm.ReadConsoleTail());
            case VmState.Stopped:
                throw new InvalidOperationException("The VM is stopped.");
        }
    }

    /// <summary>
    /// Turns a failed agent call into what the caller should see. If the VM is halting, wait briefly so a crash is reported
    /// as <see cref="VmFailedException"/> rather than as a broken connection.
    /// </summary>
    internal async Task<Exception> FailureAsync(Exception e)
    {
        if (!_gone.IsCancellationRequested && e is IOException or OperationCanceledException)
        {
            try
            {
                await _vm.Halted.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
        }
        if (_gone.IsCancellationRequested)
        {
            return _stopRequested
                ? new InvalidOperationException("The VM was stopped.", e)
                : new VmFailedException("The VM stopped unexpectedly.", _vm.ReadConsoleTail());
        }
        return e is AgentException or InvalidDataException
            ? new LinuxVmException($"The guest agent call failed: {e.Message}", e)
            : new LinuxVmException($"The guest agent connection failed: {e.Message}", e);
    }

    void OnHalted()
    {
        // Also when a StopAsync was cancelled while it waited for this halt: the VM is off either way.
        _state = _stopRequested ? VmState.Stopped : VmState.Crashed;
        _gone.Cancel();
    }

    public override async Task StopAsync(
        TimeSpan? gracePeriod = null,
        CancellationToken ct = default
    )
    {
        TimeSpan grace = gracePeriod ?? DefaultGrace;
        if (grace < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(gracePeriod),
                "The grace period can't be negative."
            );
        await _stopLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state == VmState.Running && !_gone.IsCancellationRequested)
            {
                _stopRequested = true;
                try
                {
                    using CancellationTokenSource call =
                        CancellationTokenSource.CreateLinkedTokenSource(ct);
                    call.CancelAfter(CallTimeout);
                    uint graceMs = (uint)Math.Min(grace.TotalMilliseconds, uint.MaxValue);
                    await CallAsync(
                            Frames.UInt(FrameType.Shutdown, graceMs),
                            FrameType.ShutdownStarted,
                            call.Token
                        )
                        .ConfigureAwait(false);
                }
                // The agent may power off before its reply arrives.
                catch (Exception e)
                    when (e
                            is IOException
                                or AgentException
                                or InvalidDataException
                                or ObjectDisposedException
                        || (e is OperationCanceledException && !ct.IsCancellationRequested)
                    ) { }
                try
                {
                    // The agent waits the grace period, kills what's left and powers off.
                    await _vm
                        .Halted.WaitAsync(grace + TimeSpan.FromSeconds(10), ct)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Trace.TraceWarning(
                        "microvm: the guest did not power off in time; stopping it from the host."
                    );
                }
                _state = VmState.Stopped;
            }
            await TearDownAsync().ConfigureAwait(false);
        }
        finally
        {
            _stopLock.Release();
        }
    }

    /// <summary>Releases the agent connection and the backend (openvmm process, sockets, directory). Never throws.</summary>
    async Task TearDownAsync()
    {
        _stopRequested = true;
        if (_state == VmState.Running)
            _state = VmState.Stopped;
        try
        {
            if (_main is not null)
                await _main.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Trace.TraceWarning($"microvm: disposing the main process failed: {e.Message}");
        }
        await _vm.DisposeAsync().ConfigureAwait(false);
        if (!_gone.IsCancellationRequested)
            _gone.Cancel();
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            await StopAsync(DisposeGrace, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Trace.TraceWarning($"microvm: stopping the VM failed: {e.Message}");
            await TearDownAsync().ConfigureAwait(false);
        }
        _stopLock.Dispose();
        // _gone is not disposed: the halt callback may still run on another thread.
    }
}
