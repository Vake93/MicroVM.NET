using MicroVM.Agent;
using MicroVM.OpenVmm;

namespace MicroVM;

/// <summary>The steps every VM start shares: check the host, prepare the image, create the VM (paused).</summary>
internal static class VmBoot
{
    public static readonly string KernelCmdline =
        $"console={RuntimeAssets.ConsoleDevice} panic=-1 quiet";

    /// <summary>Host port 0: tries before giving up when another process takes the chosen port first.</summary>
    const int FreePortAttempts = 3;

    /// <summary>
    /// Returns a created, not yet started VM. Maps internal failures to the public exceptions.
    /// <paramref name="ownArguments"/> are kernel arguments of the library's own (the agent's shell mode); they go
    /// before <see cref="LinuxVmOptions.KernelArguments"/>. <paramref name="tempDiskPath"/> is the file of
    /// <see cref="LinuxVmOptions.TempDisk"/>, which the caller has attached. <paramref name="measurement"/> is null when
    /// the start isn't measured.
    /// </summary>
    public static async Task<(
        PreparedImage Image,
        IVmInstance Vm,
        VmNetwork? Network,
        SharePlan.Planned Shares
    )> CreateAsync(
        LinuxVmOptions options,
        IReadOnlyList<string> ownArguments,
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
            .. ownArguments,
            .. tempDiskPath is null ? [] : new string[] { AgentProtocol.TempDiskArgument },
            .. NestedArguments(options.NestedVirtualization, RuntimeAssets.IsArm64),
            .. options.KernelArguments,
        ]);
        VmNetwork? network = NetworkPlan.Create(options.Network);
        SharePlan.Planned shares = SharePlan.Create(options.Shares, host);
        CheckHost(host, shares.Devices.Count > 0, options.NestedVirtualization);
        CheckHostMemory(options.MemoryMb, host.TotalMemoryBytes);

        RuntimeAssets assets = RuntimeAssets.Locate(options.RuntimeDirectory);
        PreparedImage prepared = await PrepareImageAsync(options, assets.Agent, ct)
            .ConfigureAwait(false);
        measurement?.ImageReady(prepared.Converted);

        CheckMemory(options.MemoryMb, prepared.RootfsBytes, prepared.Image.Description);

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

    static void CheckHost(IHostPlatform host, bool needsShares, bool needsNested)
    {
        HostCheck check = host.CheckHost();
        if (!check.CanRun)
            throw new HostNotSupportedException(check.Reason ?? "This host can't run VMs.");
        if (needsShares && !check.Shares)
            throw new HostNotSupportedException("This host can't share folders with a VM.");
        CheckNested(needsNested, check);
    }

    static async Task<PreparedImage> PrepareImageAsync(
        LinuxVmOptions options,
        string agentPath,
        CancellationToken ct
    )
    {
        try
        {
            ImagePipeline pipeline = new(
                new BlobStore(BlobStore.DefaultRoot),
                new ImageLimits(),
                RegistrySession.Shared,
                preferCached: options.Pull == PullPolicy.IfMissing
            );
            return await pipeline
                .PrepareAsync(
                    options.Image.Value,
                    options.Image.IsArchive,
                    agentPath,
                    options.Rootfs,
                    ct
                )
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
                    || NetworkPlan.FindUnavailablePort(network) is not { } taken
                )
                    throw ToPublic(e);
                if (attempt < FreePortAttempts && WasPicked(taken.Port, network, networkOptions))
                {
                    // Another process took the free port; pick again.
                    spec = spec with { Network = NetworkPlan.Create(networkOptions) };
                    continue;
                }
                throw NetworkPlan.CannotForward(taken.Port, taken.Reason, e);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new LinuxVmException($"Creating the VM failed: {e.Message}", e);
            }
        }
    }

    /// <summary>Whether <paramref name="port"/>, one of the network's, was asked for as host port 0.</summary>
    static bool WasPicked(VmPortForward port, VmNetwork network, NetworkOptions? options)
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

    /// <summary>
    /// An initramfs that holds the image is unpacked into RAM, and the kernel needs room to unpack it (SPEC section 7).
    /// With an EROFS disk <paramref name="rootfsBytes"/> is 0, and the minimum the options already checked is enough.
    /// </summary>
    internal static void CheckMemory(int memoryMb, long rootfsBytes, string what)
    {
        long rootfsMb = (rootfsBytes + (1 << 20) - 1) >> 20;
        long needed = 2 * rootfsMb + LinuxVmOptions.MinMemoryMb;
        if (memoryMb < needed)
            throw new LinuxVmException(
                $"{what} needs at least {needed} MB of memory ({rootfsMb} MB image, held twice while unpacking, plus {LinuxVmOptions.MinMemoryMb} MB). MemoryMb is {memoryMb}."
            );
    }
}
