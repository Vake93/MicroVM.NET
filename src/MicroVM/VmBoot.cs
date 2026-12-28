using MicroVM.Agent;
using MicroVM.OpenVmm;

namespace MicroVM;

/// <summary>The steps every VM start shares: check the host, prepare the image, create the VM (paused).</summary>
internal static class VmBoot
{
    public static readonly string KernelCmdline =
        $"console={RuntimeAssets.ConsoleDevice} panic=-1 quiet";

    /// <summary>Host port 0: tries before giving up when another process takes the chosen port first.</summary>
    private const int FreePortAttempts = 3;

    /// <summary>
    /// Returns a created, not yet started VM. Maps internal failures to the public exceptions.
    /// <paramref name="tempDiskPath"/> is the file of <see cref="LinuxVmOptions.TempDisk"/>, which the caller has
    /// attached. <paramref name="measurement"/> is null when the start isn't measured.
    /// </summary>
    public static async Task<(
        PreparedImage Image,
        IVmInstance Vm,
        VmNetwork? Network,
        SharePlan.Planned Shares
    )> CreateAsync(
        LinuxVmOptions options,
        string? tempDiskPath,
        StartMeasurement? measurement,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        // Validate before any download.
        options.Validate();
        IHostPlatform host = HostPlatforms.Current;
        string cmdline = BuildCmdline([
            .. tempDiskPath is null ? [] : new string[] { AgentProtocol.TempDiskArgument },
            .. NestedArguments(options.NestedVirtualization, RuntimeAssets.IsArm64),
            .. options.KernelArguments,
        ]);
        VmNetwork? network = NetworkPlan.Create(options.Network, host);
        SharePlan.Planned shares = SharePlan.Create(options.Shares, host);
        CheckHost(host, shares.Devices.Count > 0, options.NestedVirtualization);
        CheckHostMemory(options.MemoryMb, host.TotalMemoryBytes);

        RuntimeAssets assets = RuntimeAssets.Locate(options.RuntimeDirectory, host);
        PreparedImage prepared = await PrepareImageAsync(options, host, assets.Agent, ct)
            .ConfigureAwait(false);
        measurement?.ImageReady(prepared.Converted);

        VmSpec spec = new()
        {
            KernelPath = assets.Kernel,
            InitrdPath = prepared.InitrdPath,
            RootDiskPath = prepared.DiskPath,
            TempDiskPath = tempDiskPath,
            KernelCmdline = cmdline,
            Cpus = options.Cpus,
            MemoryMb = options.MemoryMb,
            NestedVirtualization = options.NestedVirtualization,
            Network = network,
            Shares = shares.Devices,
            LogId = prepared.Image.Description,
        };
        (IVmInstance vm, network) = await CreateVmAsync(
                new OpenVmmBackend(host, assets.OpenVmm),
                host,
                spec,
                options.Network,
                ct
            )
            .ConfigureAwait(false);
        measurement?.VmCreated();
        return (prepared, vm, network, shares);
    }

    /// <summary>The public exception for a backend failure.</summary>
    public static VmFailedException ToPublic(VmBackendException e) => new(e.Message, e.ConsoleTail);

    private static void CheckHost(IHostPlatform host, bool needsShares, bool needsNested)
    {
        HostCheck check = host.CheckHost();
        if (!check.CanRun)
            throw new HostNotSupportedException(check.Reason ?? "This host can't run VMs.");
        if (needsShares && !check.Shares)
            throw new HostNotSupportedException("This host can't share folders with a VM.");
        CheckNested(needsNested, check);
    }

    private static async Task<PreparedImage> PrepareImageAsync(
        LinuxVmOptions options,
        IHostPlatform host,
        string agentPath,
        CancellationToken ct
    )
    {
        try
        {
            ImagePipeline pipeline = new(
                new BlobStore(BlobStore.DefaultRoot, host.CreateUserDirectory),
                new ImageLimits(),
                RegistrySession.Shared,
                preferCached: options.Pull == PullPolicy.IfMissing,
                options.PrepareRootfs,
                options.RegistryCredentials?.ToLogin()
            );
            return await pipeline
                .PrepareAsync(options.Image.Value, options.Image.IsArchive, agentPath, ct)
                .ConfigureAwait(false);
        }
        catch (ImagePipelineException e)
        {
            throw new ImageException(e.Message, e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new LinuxVmException($"Preparing the image failed: {e.Message}", e);
        }
    }

    /// <summary>
    /// Creates the VM. Returns the network it was created with: if another process took a picked host port first,
    /// that's a new one, planned again from <paramref name="networkOptions"/>.
    /// </summary>
    internal static async Task<(IVmInstance Vm, VmNetwork? Network)> CreateVmAsync(
        IVmBackend backend,
        IHostPlatform host,
        VmSpec spec,
        NetworkOptions? networkOptions,
        CancellationToken ct
    )
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                IVmInstance vm = await backend.CreateAsync(spec, ct).ConfigureAwait(false);
                return (vm, spec.Network);
            }
            catch (VmBackendException e)
            {
                // OpenVMM binds forwarded ports while creating the VM. Name the port, rather than its socket error.
                if (
                    spec.Network is not { } network
                    || NetworkPlan.FindUnavailablePort(network, host) is not { } taken
                )
                    throw ToPublic(e);
                if (attempt < FreePortAttempts && WasPicked(taken.Port, network, networkOptions))
                {
                    // Another process took the free port; pick again.
                    spec = spec with { Network = NetworkPlan.Create(networkOptions, host) };
                    continue;
                }
                throw NetworkPlan.CannotForward(taken.Port, host, taken.Reason, e);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new LinuxVmException($"Creating the VM failed: {e.Message}", e);
            }
        }
    }

    /// <summary>Whether <paramref name="port"/>, one of the network's, was asked for as host port 0.</summary>
    private static bool WasPicked(VmPortForward port, VmNetwork network, NetworkOptions? options)
    {
        // Planned ports keep the order of the options.
        int index = 0;
        while (!network.Ports[index].Equals(port))
            index++;
        return options is not null && options.Ports[index].Host == 0;
    }

    /// <summary>
    /// With nested virtualization off, the x64 guest's built-in KVM would fail its two vendor initcalls and print
    /// "not supported" errors into every console tail. kernel/build.sh checks that both names still exist.
    /// </summary>
    internal static IReadOnlyList<string> NestedArguments(bool nested, bool arm64) =>
        nested || arm64 ? [] : ["initcall_blacklist=svm_init,vt_init"];

    internal static void CheckNested(bool requested, HostCheck check)
    {
        if (requested && !check.NestedVirtualization)
            throw new HostNotSupportedException(
                "NestedVirtualization is on, but this host can't give guests hardware virtualization. "
                    + (check.NestedVirtualizationReason ?? "")
            );
    }

    /// <summary>Our arguments, then <paramref name="extra"/> (checked by <see cref="LinuxVmOptions.Validate"/>).</summary>
    internal static string BuildCmdline(IReadOnlyList<string> extra) =>
        string.Join(" ", [KernelCmdline, .. extra]);

    /// <summary>Checked here because OpenVMM only says that the paging file is too small, or on Linux nothing at all.</summary>
    internal static void CheckHostMemory(int memoryMb, long hostBytes)
    {
        long hostMb = hostBytes >> 20;
        if (memoryMb > hostMb)
            throw new ArgumentOutOfRangeException(
                nameof(LinuxVmOptions.MemoryMb),
                memoryMb,
                $"This machine has {hostMb} MB of memory, so a VM can't have more."
            );
    }
}
