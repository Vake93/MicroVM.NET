using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// A Linux VM that runs a Docker image. Start one with
/// <see cref="StartAsync(LinuxVmOptions, VmStartProgressHandler?, CancellationToken)"/>, and dispose it to end it. Code
/// that should be testable without a VM can take an <see cref="ILinuxVm"/>.
/// </summary>
public sealed class LinuxVm : ILinuxVm
{
    /// <summary>Per stream, for <see cref="ExecAsync"/>.</summary>
    internal const int MaxCapturedOutput = 16 * 1024 * 1024;

    /// <summary>With NetworkAccess Local or Full, this name in the guest's /etc/hosts reaches the host's 127.0.0.1.</summary>
    internal const string HostLoopbackName = "host.vm.internal";

    /// <summary>The longest that a halt is reported after it broke the VM's connections.</summary>
    internal static readonly TimeSpan HaltReportDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(10);

    /// <summary>How long past the grace period a guest has to power off.</summary>
    private static readonly TimeSpan PowerOffMargin = TimeSpan.FromSeconds(10);

    /// <summary>The same with a temporary disk: up to a fifth of the guest's memory may still have to be written to it.</summary>
    private static readonly TimeSpan TempDiskPowerOffMargin = TimeSpan.FromSeconds(60);

    /// <summary>A longer grace period or StartTimeout means "wait for the guest", and doesn't fit timers or the Shutdown frame.</summary>
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromDays(30);

    private readonly IVmInstance _vm;
    private readonly LinuxVmOptions _options;
    private readonly ImageRuntimeConfig? _image;
    private readonly VmNetwork? _network;
    private readonly SharePlan.Planned _shares;
    private readonly TempDisk.Attachment? _tempDisk;
    private readonly IReadOnlyList<PortForward> _ports;
    private readonly CancellationTokenSource _gone = new();
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>Ends after <see cref="OnHalted"/>. Whoever awaits the halt itself may resume before that ran.</summary>
    private readonly Task _haltHandled;
    private readonly SemaphoreSlim _stopLock = new(1, 1);
    private readonly ActiveVm _active;
    private readonly HostCommandServer _hostCommands;
    private AgentProcess? _main;
    private volatile VmState _state = VmState.Running;
    private int _disposed;

    internal LinuxVm(
        IVmInstance vm,
        LinuxVmOptions options,
        ImageRuntimeConfig? image,
        VmNetwork? network,
        SharePlan.Planned shares,
        TempDisk.Attachment? tempDisk
    )
    {
        _tempDisk = tempDisk;
        _vm = vm;
        _options = options;
        _image = image;
        _network = network;
        _shares = shares;
        _active = new ActiveVm(options.MemoryMb * 1024L * 1024);
        _hostCommands = new HostCommandServer(this, options.HostCommands);
        // Host port 0 resolved to the port actually forwarded.
        _ports = network?.Ports.Select(NetworkPlan.ToPublic).ToArray() ?? [];
        _haltHandled = vm.Halted.ContinueWith(
            _ => OnHalted(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <inheritdoc/>
    public VmState State => _state;

    /// <inheritdoc/>
    public IReadOnlyList<PortForward> Ports => _ports;

    /// <inheritdoc/>
    public IVmProcess? MainProcess => _main;

    /// <summary>Cancelled when the VM halts, for whatever reason.</summary>
    internal CancellationToken Gone => _gone.Token;

    /// <summary>Cancelled when the host is about to ask the guest to power off, or to stop it.</summary>
    internal CancellationToken Stopping => _stopping.Token;

    internal AgentConnections Connections { get; } = new();

    /// <summary>For the timeouts of its start, its stop and its calls.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Boots the image and returns when the agent is ready and the main process has started. <paramref name="onProgress"/>
    /// follows the start, for example to show a download.
    /// </summary>
    /// <exception cref="ProcessStartException">
    /// The main process could not be started, for example because the image doesn't have the command. The VM is gone.
    /// </exception>
    public static Task<LinuxVm> StartAsync(
        LinuxVmOptions options,
        VmStartProgressHandler? onProgress = null,
        CancellationToken cancellationToken = default
    ) => BootNewAsync(options, new StartProgress(onProgress), cancellationToken);

    /// <inheritdoc cref="StartAsync(LinuxVmOptions, VmStartProgressHandler?, CancellationToken)"/>
    public static Task<LinuxVm> StartAsync(
        LinuxVmOptions options,
        CancellationToken cancellationToken
    ) => StartAsync(options, null, cancellationToken);

    /// <summary>Whether this machine can run VMs and, if not, why.</summary>
    public static HostCapabilities GetCapabilities()
    {
        HostCheck c = HostPlatforms.Current.CheckHost();
        return new HostCapabilities
        {
            CanRun = c.CanRun,
            Reason = c.Reason,
            NestedVirtualization = c.NestedVirtualization,
        };
    }

    /// <inheritdoc/>
    public async Task<ExecResult> ExecAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        AgentProcess p = await StartProcessAsync(
                command,
                options,
                hasInput: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable pScope = p.ConfigureAwait(false);
        using CancellationTokenSource tooBig = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        Task<string> stdout = p.Stdout.ReadTextAsync(MaxCapturedOutput, "standard output", tooBig);
        Task<string> stderr = p.Stderr.ReadTextAsync(MaxCapturedOutput, "standard error", tooBig);
        Task<int> exit = p.WaitForExitAsync(tooBig.Token);
        // A stream over the cap cancels the others, and its exception is the one thrown here.
        await Task.WhenAll(stdout, stderr, exit).ConfigureAwait(false);
        // Disposing p (await using) kills the process group if it is still running, including on cancellation.
        return new ExecResult(
            await exit.ConfigureAwait(false),
            await stdout.ConfigureAwait(false),
            await stderr.ConfigureAwait(false)
        );
    }

    /// <inheritdoc/>
    public async Task<IVmProcess> StartProcessAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    ) =>
        await StartProcessAsync(command, options, hasInput: true, cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc/>
    public Task<int> RunInteractiveAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    ) =>
        InteractiveSession.RunAsync(
            this,
            command,
            options,
            HostPlatforms.Current,
            cancellationToken
        );

    /// <inheritdoc/>
    public async Task<VmConnection> ConnectAsync(
        int guestPort,
        CancellationToken cancellationToken = default
    )
    {
        if (guestPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(
                nameof(guestPort),
                guestPort,
                "Ports are 1 to 65535."
            );
        ThrowIfNotRunning();
        AgentConnection connection = await AgentConnection
            .OpenAsync(this, guestPort, cancellationToken)
            .ConfigureAwait(false);
        return new VmConnection(connection, connection.CompleteWritesAsync);
    }

    /// <inheritdoc/>
    public Task<byte[]> ReadFileAsync(
        string guestPath,
        CancellationToken cancellationToken = default
    ) => this.ReadFileAsync(guestPath, GuestFiles.DefaultMaxRead, cancellationToken);

    /// <inheritdoc/>
    public async Task ReadFileAsync(
        string guestPath,
        Stream destination,
        CancellationToken cancellationToken = default
    )
    {
        GuestFiles.ThrowIfInvalid(guestPath);
        ArgumentNullException.ThrowIfNull(destination);
        ThrowIfNotRunning();
        await GuestFiles
            .ReadAsync(this, guestPath, destination, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task WriteFileAsync(
        string guestPath,
        ReadOnlyMemory<byte> content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        WriteFile file = GuestFiles.ToMessage(guestPath, options);
        ThrowIfNotRunning();
        await GuestFiles.WriteAsync(this, file, content, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task WriteFileAsync(
        string guestPath,
        Stream content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        WriteFile file = GuestFiles.ToMessage(guestPath, options);
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfNotRunning();
        await GuestFiles
            .WriteAsync(
                this,
                file,
                (stdin, end) => content.CopyToAsync(stdin, AgentProtocol.OutputChunk, end),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task StopAsync(
        TimeSpan? gracePeriod = null,
        CancellationToken cancellationToken = default
    )
    {
        TimeSpan grace = gracePeriod ?? DefaultGrace;
        if (grace < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(gracePeriod),
                "The grace period can't be negative."
            );
        if (grace > MaxTimeout)
            grace = MaxTimeout;
        await _stopLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == VmState.Running && !_gone.IsCancellationRequested)
            {
                await ShutDownGuestAsync(grace, cancellationToken).ConfigureAwait(false);
            }
            await TearDownAsync().ConfigureAwait(false);
        }
        finally
        {
            _stopLock.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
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
        // Not disposed: _gone and _stopping, as the halt callback may still run on another thread, and _stopLock, as a
        // StopAsync may still hold or wait for it. None has anything to free.
    }

    /// <summary>Runs the created VM. StartTimeout covers all of it.</summary>
    internal async Task BootAsync(
        ExecStart? mainStart,
        StartMeasurement measurement,
        StartProgress progress,
        CancellationToken ct
    )
    {
        using CancellationTokenSource startTimeout = new(
            _options.StartTimeout < MaxTimeout ? _options.StartTimeout : MaxTimeout,
            Clock
        );
        using CancellationTokenSource late = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            startTimeout.Token
        );

        AgentListener agent = new(_vm);
        await using ConfiguredAsyncDisposable agentScope = agent.ConfigureAwait(false);
        try
        {
            // Not cancelled by a halt: the backend's own error says more about why openvmm ended.
            await _vm.StartAsync(late.Token).ConfigureAwait(false);
        }
        catch (VmBackendException e)
        {
            throw VmBoot.ToPublic(e);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw StartFailure("The VM stopped before it was running.", "The VM was not running");
        }

        // From here on, a halt ends the start early.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            late.Token,
            _gone.Token
        );
        await ConfigureAgentAsync(agent, ct, timeout.Token).ConfigureAwait(false);
        _hostCommands.Start();

        if (mainStart is not null)
        {
            measurement.AgentReady();
            progress.Enter(VmStartStage.StartingMainProcess);
            await StartMainAsync(mainStart, ct, timeout.Token).ConfigureAwait(false);
        }
        progress.Enter(VmStartStage.Running);
    }

    /// <summary>
    /// A connection to the agent, for one call: one that an earlier call left, or a new one. A failure is reported as
    /// <see cref="FailureAsync"/> does.
    /// </summary>
    internal async Task<FrameStream> ConnectAgentAsync(
        CancellationToken ct,
        uint port = AgentProtocol.VsockPort
    )
    {
        ct.ThrowIfCancellationRequested();
        if (port == AgentProtocol.VsockPort && Connections.Take() is { } idle)
            return idle;
        // A guest that dies before it answers leaves the socket open, so the halt has to end the wait.
        using CancellationTokenSource call = CancellationTokenSource.CreateLinkedTokenSource(
            ct,
            _gone.Token
        );
        try
        {
            return new FrameStream(
                await _vm.ConnectVsockAsync(port, call.Token).ConfigureAwait(false)
            );
        }
        catch (Exception e)
            when (e is IOException or ObjectDisposedException
                || (e is OperationCanceledException && !ct.IsCancellationRequested)
            )
        {
            throw await FailureAsync(e).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Turns a failed agent call into what the caller should see. If the VM is halting, wait briefly so a crash is reported
    /// as <see cref="VmFailedException"/> rather than as a broken connection.
    /// </summary>
    internal async Task<Exception> FailureAsync(Exception e)
    {
        if (!_gone.IsCancellationRequested && e is IOException or OperationCanceledException)
            await WaitBrieflyForHaltAsync().ConfigureAwait(false);
        if (_gone.IsCancellationRequested)
        {
            return _stopping.IsCancellationRequested
                ? new InvalidOperationException("The VM was stopped.", e)
                : Failed("The VM stopped unexpectedly.");
        }
        return e is AgentException or InvalidDataException
            ? new LinuxVmException($"The guest agent call failed: {e.Message}", e)
            : new LinuxVmException($"The guest agent connection failed: {e.Message}", e);
    }

    private static async Task<LinuxVm> BootNewAsync(
        LinuxVmOptions options,
        StartProgress progress,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        options = options.Copy();
        // Before the measurement: a disk in use is a mistake in the caller's code, not a VM that failed to start.
        TempDisk.Attachment? tempDisk = options.TempDisk?.Attach();
        StartMeasurement measurement = new(options.Image);
        LinuxVm? vm = null;
        try
        {
            (
                PreparedImage prepared,
                IVmInstance instance,
                VmNetwork? network,
                SharePlan.Planned shares
            ) = await VmBoot
                .CreateAsync(options, tempDisk?.Path, measurement, progress, ct)
                .ConfigureAwait(false);
            ImageRuntimeConfig? image = prepared.Image.Config.Config;
            vm = new LinuxVm(instance, options, image, network, shares, tempDisk);
            await vm.BootAsync(ExecRequests.ForMain(image, options), measurement, progress, ct)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            ExceptionDispatchInfo? handlerFailure = progress.HandlerFailure;
            measurement.Failed(handlerFailure?.SourceException ?? e);
            // The guest is healthy, so let it unmount the temporary disk instead of cutting it off.
            if (vm is not null && (e is ProcessStartException || handlerFailure is not null))
                await vm.StopAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
            else if (vm is not null)
                await vm.TearDownAsync().ConfigureAwait(false);
            else if (tempDisk is not null)
                await tempDisk.DisposeAsync().ConfigureAwait(false);
            handlerFailure?.Throw();
            throw;
        }
        measurement.Succeeded();
        vm.BecomeActive();
        return vm;
    }

    /// <summary>One request frame, one reply frame of type <paramref name="expected"/>.</summary>
    private static async Task<Frame> ExchangeAsync(
        FrameStream frames,
        ReadOnlyMemory<byte> request,
        FrameType expected,
        CancellationToken ct
    )
    {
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

    private void BecomeActive()
    {
        _active.Begin();
        // It may have halted just before Begin, when OnHalted had nothing to end yet.
        if (_gone.IsCancellationRequested)
            EndActive();
    }

    private void EndActive() => _active.End(requested: _state != VmState.Crashed);

    /// <summary>A guest-subnet address for the host's 127.0.0.1 (SPEC section 9, NetworkAccess Local and Full).</summary>
    private async Task<IPAddress> MapHostLoopbackAsync(
        CancellationToken ct,
        CancellationToken timeout
    )
    {
        try
        {
            return await _vm.MapHostAddressAsync(IPAddress.Loopback, timeout).ConfigureAwait(false);
        }
        catch (VmBackendException e)
        {
            throw VmBoot.ToPublic(e);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw StartFailure(
                "The VM stopped before its network device started.",
                "The guest's network device did not start"
            );
        }
    }

    /// <summary>What the agent sets up the guest's network device with.</summary>
    private async Task<Network> GuestNetworkAsync(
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

    /// <summary>
    /// Waits for the agent to connect, sends Configure on that connection, and checks that the agent speaks our
    /// protocol.
    /// </summary>
    private async Task ConfigureAgentAsync(
        AgentListener agent,
        CancellationToken ct,
        CancellationToken timeout
    )
    {
        ConfigureResponse response;
        try
        {
            FrameStream frames = new(await agent.TakeAsync(timeout).ConfigureAwait(false));
            await using ConfiguredAsyncDisposable framesScope = frames.ConfigureAwait(false);
            Network? guestNetwork = _network is { } network
                ? await GuestNetworkAsync(network, ct, timeout).ConfigureAwait(false)
                : null;
            ConfigureRequest request = new(
                AgentProtocol.Version,
                UnixTimeNanos(), // the guest's clock starts from this, so nothing slow may follow
                "vm-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)),
                guestNetwork,
                _shares.Mounts,
                _options.NestedVirtualization,
                _hostCommands.Names
            );
            Frame reply = await ExchangeAsync(
                    frames,
                    request.Encode(),
                    FrameType.Configured,
                    timeout
                )
                .ConfigureAwait(false);
            response = ConfigureResponse.Decode(reply.Payload);
            await Connections.ReturnAsync(frames).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            if (e is IOException)
                await WaitBrieflyForHaltAsync().ConfigureAwait(false);
            throw e is IOException && !_gone.IsCancellationRequested
                ? Failed($"The connection to the guest agent failed: {e.Message}")
                : StartFailure(
                    "The VM stopped before its agent was ready.",
                    "The guest agent was not ready"
                );
        }
        catch (AgentException e)
        {
            throw Failed($"The guest agent rejected its configuration: {e.Message}");
        }
        catch (InvalidDataException e)
        {
            throw Failed(
                $"The guest agent's reply was not understood ({e.Message}). Use the runtime files from the same release."
            );
        }
        if (response.ProtocolVersion != AgentProtocol.Version)
            throw Failed(
                $"The guest agent speaks protocol {response.ProtocolVersion}, the library {AgentProtocol.Version}. Use the runtime files from the same release."
            );
    }

    private async Task StartMainAsync(
        ExecStart start,
        CancellationToken ct,
        CancellationToken timeout
    )
    {
        try
        {
            _main = await AgentProcess
                .StartAsync(this, start, hasInput: true, dropUnreadOutput: true, null, timeout)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw StartFailure(
                "The VM stopped before its main process started.",
                "The guest agent did not start the image's main process"
            );
        }
    }

    private VmFailedException Failed(string message) => new(message, _vm.ReadConsoleTail());

    /// <summary>Why a start step was cut short: the VM halted, or <paramref name="late"/> took past StartTimeout.</summary>
    private VmFailedException StartFailure(string stopped, string late) =>
        Failed(
            _gone.IsCancellationRequested
                ? stopped
                : $"{late} within {_options.StartTimeout.TotalSeconds:F0} s (StartTimeout)."
        );

    private async Task<AgentProcess> StartProcessAsync(
        IReadOnlyList<string> command,
        ExecOptions? options,
        bool hasInput,
        CancellationToken ct
    )
    {
        ExecStart start = ExecRequests.ForExec(_image, _options, command, options);
        ThrowIfNotRunning();
        ExecMeasurement measurement = new();
        try
        {
            return await AgentProcess
                .StartAsync(this, start, hasInput, dropUnreadOutput: false, measurement, ct)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            measurement.Failed(e);
            throw;
        }
    }

    private long UnixTimeNanos() => (Clock.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100;

    private void ThrowIfNotRunning()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        switch (_state)
        {
            case VmState.Crashed:
                throw Failed("The VM stopped unexpectedly.");
            case VmState.Stopped:
                throw new InvalidOperationException("The VM is stopped.");
        }
    }

    /// <summary>When a VM halts, its connections break a moment before the halt is reported.</summary>
    private async Task WaitBrieflyForHaltAsync()
    {
        try
        {
            await _haltHandled.WaitAsync(HaltReportDelay, Clock).ConfigureAwait(false);
        }
        catch (TimeoutException) { }
    }

    private void OnHalted()
    {
        // Also when a StopAsync was cancelled while it waited for this halt: the VM is off either way.
        _state = _stopping.IsCancellationRequested ? VmState.Stopped : VmState.Crashed;
        _gone.Cancel();
        EndActive();
    }

    /// <summary>Asks the guest to power off, and waits for it.</summary>
    private async Task ShutDownGuestAsync(TimeSpan grace, CancellationToken ct)
    {
        bool accepted = false;
        try
        {
            using CancellationTokenSource callTimeout = new(CallTimeout, Clock);
            using CancellationTokenSource call = CancellationTokenSource.CreateLinkedTokenSource(
                ct,
                callTimeout.Token
            );
            uint graceMs = (uint)grace.TotalMilliseconds;
            FrameStream frames = Connections.Take()
                ?? new FrameStream(
                    await _vm.ConnectVsockAsync(AgentProtocol.VsockPort, call.Token)
                        .ConfigureAwait(false)
                );
            await using ConfiguredAsyncDisposable framesScope = frames.ConfigureAwait(false);
            call.Token.ThrowIfCancellationRequested();
            // Not before: until the guest is asked, a halt is a crash.
            await _stopping.CancelAsync().ConfigureAwait(false);
            await Connections.CloseAsync().ConfigureAwait(false);
            await ExchangeAsync(
                    frames,
                    Frames.UInt(FrameType.Shutdown, graceMs),
                    FrameType.ShutdownStarted,
                    call.Token
                )
                .ConfigureAwait(false);
            accepted = true;
        }
        // The agent may power off before its reply arrives, or already be gone. Whatever went wrong, the caller tears
        // the VM down.
        catch (Exception) when (!ct.IsCancellationRequested) { }
        try
        {
            // The agent waits the grace period, kills what's left and powers off.
            TimeSpan margin =
                accepted && _tempDisk is not null ? TempDiskPowerOffMargin : PowerOffMargin;
            await _haltHandled.WaitAsync(grace + margin, Clock, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Trace.TraceWarning(
                "microvm: the guest did not power off in time; stopping it from the host."
            );
        }
    }

    /// <summary>Releases the agent connections and the backend (openvmm process, sockets, directory). Never throws.</summary>
    private async Task TearDownAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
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
        await Connections.CloseAsync().ConfigureAwait(false);
        await _vm.DisposeAsync().ConfigureAwait(false);
        if (_tempDisk is not null)
        {
            if (_vm.Ended)
                await _tempDisk.DisposeAsync().ConfigureAwait(false);
            else // another VM on the same disk would damage it
                Trace.TraceWarning(
                    "microvm: openvmm could not be stopped; its temporary disk stays in use."
                );
        }
        if (!_gone.IsCancellationRequested)
            _gone.Cancel();
        EndActive();
    }
}
