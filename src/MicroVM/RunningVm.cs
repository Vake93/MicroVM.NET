using System.Buffers;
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

    /// <summary>Longer ones mean "wait for the guest", and don't fit timers or the Shutdown frame.</summary>
    static readonly TimeSpan MaxGrace = TimeSpan.FromDays(30);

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
    readonly ActiveVm _active;
    readonly TextSignal _agentListening = new(AgentProtocol.ListeningMessage);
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
        _active = new ActiveVm(options.MemoryMb * 1024L * 1024);
        // Host port 0 resolved to the port actually forwarded.
        _ports = network
            ?.Ports.Select(p => new PortForward(p.HostPort, p.GuestPort)
            {
                Protocol = p.Protocol == VmProtocol.Udp ? PortProtocol.Udp : PortProtocol.Tcp,
                HostAddress = p.HostAddress,
            })
            .ToArray()
            ?? [];
        vm.ConsoleOutput += output => _agentListening.Append(output.Span);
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
        StartMeasurement measurement = new(options.Image);
        RunningVm? vm = null;
        try
        {
            (
                PreparedImage prepared,
                IVmInstance instance,
                VmNetwork? network,
                SharePlan.Planned shares
            ) = await VmBoot.CreateAsync(options, [], measurement, ct).ConfigureAwait(false);
            ImageRuntimeConfig? image = prepared.Image.Config.Config;
            vm = new RunningVm(instance, options, image, network, shares);
            await vm.BootAsync(ExecRequests.ForMain(image, options), measurement, ct)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            measurement.Failed(e);
            if (vm is not null)
                await vm.TearDownAsync().ConfigureAwait(false);
            throw;
        }
        measurement.Succeeded();
        vm.BecomeActive();
        return vm;
    }

    void BecomeActive()
    {
        _active.Begin();
        // It may have halted just before Begin, when OnHalted had nothing to end yet.
        if (_gone.IsCancellationRequested)
            EndActive();
    }

    void EndActive() => _active.End(requested: _state != VmState.Crashed);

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

    async Task BootAsync(ExecStart? mainStart, StartMeasurement measurement, CancellationToken ct)
    {
        try
        {
            await _vm.StartAsync(ct).ConfigureAwait(false);
        }
        catch (VmBackendException e)
        {
            throw new VmFailedException(e.Message, e.ConsoleTail);
        }

        // StartTimeout covers everything from here on, and a halt ends it early.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            _gone.Token
        );
        timeout.CancelAfter(_options.StartTimeout);
        Network? guestNetwork = _network is { } network
            ? await GuestNetworkAsync(network, ct, timeout.Token).ConfigureAwait(false)
            : null;
        await ConfigureAgentAsync(guestNetwork, ct, timeout.Token).ConfigureAwait(false);

        if (mainStart is null)
            return;
        measurement.AgentReady();
        await StartMainAsync(mainStart, ct, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>What the agent sets up the guest's network device with.</summary>
    async Task<Network> GuestNetworkAsync(
        VmNetwork network,
        CancellationToken ct,
        CancellationToken timeout
    )
    {
        List<HostEntry> extraHosts = [];
        if (network.AllowHostAccess)
        {
            IPAddress loopback = await MapHostLoopbackAsync(ct, timeout).ConfigureAwait(false);
            extraHosts.Add(new HostEntry(HostLoopbackName, loopback.ToString()));
        }
        return new Network(
            $"{network.GuestAddress}/{network.Subnet.PrefixLength}",
            network.Gateway.ToString(),
            network.Dns is { } dns ? [dns.ToString()] : [],
            extraHosts
        );
    }

    /// <summary>Sends Configure once the agent listens, and checks that it speaks our protocol.</summary>
    async Task ConfigureAgentAsync(
        Network? guestNetwork,
        CancellationToken ct,
        CancellationToken timeout
    )
    {
        ConfigureRequest request = new(
            AgentProtocol.Version,
            0, // set on each attempt
            "vm-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)),
            guestNetwork,
            _shares.Mounts,
            _options.NestedVirtualization
        );

        ConfigureResponse response;
        try
        {
            response = await SendConfigureAsync(request, timeout).ConfigureAwait(false);
        }
        catch (Exception e)
            when (e is IOException or OperationCanceledException && timeout.IsCancellationRequested)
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
        if (response.ProtocolVersion != AgentProtocol.Version)
            throw new VmFailedException(
                $"The guest agent speaks protocol {response.ProtocolVersion}, the library {AgentProtocol.Version}. Use the runtime files from the same release.",
                _vm.ReadConsoleTail()
            );
    }

    /// <summary>Retries until the agent answers or <paramref name="timeout"/> is cancelled.</summary>
    async Task<ConfigureResponse> SendConfigureAsync(
        ConfigureRequest request,
        CancellationToken timeout
    )
    {
        while (true)
        {
            bool listening = _agentListening.Seen;
            try
            {
                using CancellationTokenSource attempt =
                    CancellationTokenSource.CreateLinkedTokenSource(timeout);
                attempt.CancelAfter(ConfigureAttemptTimeout);
                // The guest's clock starts from this, and the guest takes a while to boot, so take the time only once
                // the agent has accepted the connection.
                Frame reply = await CallAsync(
                        () => (request with { UnixTimeNanos = UnixTimeNanos() }).Encode(),
                        FrameType.Configured,
                        attempt.Token
                    )
                    .ConfigureAwait(false);
                return ConfigureResponse.Decode(reply.Payload);
            }
            catch (Exception e)
                when (e is IOException or OperationCanceledException
                    && !timeout.IsCancellationRequested
                )
            {
                // The agent isn't listening yet. It runs Configure once, so a retry after a late reply is safe.
                await _agentListening
                    .DelayAsync(TimeSpan.FromMilliseconds(5), listening, timeout)
                    .ConfigureAwait(false);
            }
        }
    }

    async Task StartMainAsync(ExecStart start, CancellationToken ct, CancellationToken timeout)
    {
        try
        {
            _main = await AgentProcess
                .StartAsync(this, start, dropUnreadOutput: true, null, timeout)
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
        Stream stream,
        string name,
        CancellationTokenSource onTooBig
    )
    {
        OutputStream from = (OutputStream)stream;
        List<ReadOnlyMemory<byte>> chunks = [];
        int length = 0;
        while (
            await from.ReadChunkAsync(onTooBig.Token).ConfigureAwait(false)
                is { IsEmpty: false } chunk
        )
        {
            length += chunk.Length;
            if (length > MaxCapturedOutput)
            {
                await onTooBig.CancelAsync().ConfigureAwait(false);
                throw new LinuxVmException(
                    $"The command wrote more than {MaxCapturedOutput / (1024 * 1024)} MiB to {name}, so it was killed. Use StartProcessAsync to stream large output."
                );
            }
            chunks.Add(chunk);
        }
        if (chunks.Count == 1)
            return Encoding.UTF8.GetString(chunks[0].Span);
        // Joined before decoding: a character can be split between two chunks.
        byte[] joined = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            int at = 0;
            foreach (ReadOnlyMemory<byte> chunk in chunks)
            {
                chunk.Span.CopyTo(joined.AsSpan(at));
                at += chunk.Length;
            }
            return Encoding.UTF8.GetString(joined, 0, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(joined);
        }
    }

    public override async Task<VmProcess> StartProcessAsync(
        ExecOptions options,
        CancellationToken ct = default
    )
    {
        ExecStart start = ExecRequests.ForExec(_image, _options, options);
        ThrowIfNotRunning();
        ExecMeasurement measurement = new();
        try
        {
            return await AgentProcess
                .StartAsync(this, start, dropUnreadOutput: false, measurement, ct)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            measurement.Failed(e);
            throw;
        }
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
        Func<ReadOnlyMemory<byte>> request,
        FrameType expected,
        CancellationToken ct
    )
    {
        FrameStream frames = new(
            await _vm.ConnectVsockAsync(AgentProtocol.VsockPort, ct).ConfigureAwait(false)
        );
        await using ConfiguredAsyncDisposable framesScope = frames.ConfigureAwait(false);
        await frames.WriteAsync(request(), ct).ConfigureAwait(false);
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

    static long UnixTimeNanos() => (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks * 100;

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
        EndActive();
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
        if (grace > MaxGrace)
            grace = MaxGrace;
        await _stopLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_state == VmState.Running && !_gone.IsCancellationRequested)
            {
                _stopRequested = true;
                await ShutDownGuestAsync(grace, ct).ConfigureAwait(false);
                _state = VmState.Stopped;
            }
            await TearDownAsync().ConfigureAwait(false);
        }
        finally
        {
            _stopLock.Release();
        }
    }

    /// <summary>Asks the guest to power off, and waits for it a little longer than the grace period.</summary>
    async Task ShutDownGuestAsync(TimeSpan grace, CancellationToken ct)
    {
        try
        {
            using CancellationTokenSource call = CancellationTokenSource.CreateLinkedTokenSource(
                ct
            );
            call.CancelAfter(CallTimeout);
            uint graceMs = (uint)grace.TotalMilliseconds;
            await CallAsync(
                    () => Frames.UInt(FrameType.Shutdown, graceMs),
                    FrameType.ShutdownStarted,
                    call.Token
                )
                .ConfigureAwait(false);
        }
        // The agent may power off before its reply arrives, or already be gone. Whatever went wrong, the caller tears
        // the VM down.
        catch (Exception) when (!ct.IsCancellationRequested) { }
        try
        {
            // The agent waits the grace period, kills what's left and powers off.
            await _vm.Halted.WaitAsync(grace + TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Trace.TraceWarning(
                "microvm: the guest did not power off in time; stopping it from the host."
            );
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
        EndActive();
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
        // Not disposed: _gone, as the halt callback may still run on another thread, and _stopLock, as a StopAsync may
        // still hold or wait for it. Neither has anything to free.
    }
}
