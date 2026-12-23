using MicroVM.OpenVmm;

namespace MicroVM;

/// <summary>The steps every VM start shares: check the host, prepare the image, create the VM (paused).</summary>
internal static class VmBoot
{
    public static readonly string KernelCmdline =
        $"console={RuntimeAssets.ConsoleDevice} panic=-1 quiet";

    /// <summary>
    /// Returns a created, not yet started VM. Maps internal failures to the public exceptions.
    /// <paramref name="ownArguments"/> are kernel arguments of the library's own (the agent's shell mode); they go
    /// before <see cref="LinuxVmOptions.KernelArguments"/>.
    /// </summary>
    public static async Task<(
        PreparedImage Image,
        IVmInstance Vm,
        VmNetwork? Network,
        SharePlan.Planned Shares
    )> CreateAsync(LinuxVmOptions options, IReadOnlyList<string> ownArguments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Validate before any download.
        options.Validate();
        ImageRef image = options.Image;
        int cpus = options.Cpus;
        int memoryMb = options.MemoryMb;
        NetworkOptions? networkOptions = options.Network;
        IHostPlatform host = HostPlatforms.Current;
        string cmdline = BuildCmdline([
            .. ownArguments,
            .. NestedArguments(options.NestedVirtualization, RuntimeAssets.IsArm64),
            .. options.KernelArguments,
        ]);
        VmNetwork? network = NetworkPlan.Create(networkOptions);
        SharePlan.Planned shares = SharePlan.Create(options.Shares, host);

        HostCheck check = host.CheckHost();
        if (!check.CanRun)
            throw new HostNotSupportedException(check.Reason ?? "This host can't run VMs.");
        if (shares.Devices.Count > 0 && !check.Shares)
            throw new HostNotSupportedException("This host can't share folders with a VM.");
        CheckNested(options.NestedVirtualization, check);

        RuntimeAssets assets = RuntimeAssets.Locate(options.RuntimeDirectory);
        PreparedImage prepared;
        try
        {
            using HttpClient http = RegistryClient.CreateHttpClient();
            ImagePipeline pipeline = new(
                new BlobStore(BlobStore.DefaultRoot),
                new ImageLimits(),
                http
            );
            prepared = await pipeline
                .PrepareAsync(image.Value, image.IsArchive, assets.Agent, options.Rootfs, ct)
                .ConfigureAwait(false);
        }
        catch (ImagePipelineException e)
        {
            throw new ImageException(e.Message, e);
        }
        catch (HttpRequestException e)
        {
            throw new ImageException(
                $"Could not reach the registry for {image.Value}: {e.Message}",
                e
            );
        }

        CheckMemory(memoryMb, prepared.RootfsBytes, prepared.Image.Description);

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                IVmInstance vm = await new OpenVmmBackend(host, assets.OpenVmm)
                    .CreateAsync(
                        new VmSpec
                        {
                            KernelPath = assets.Kernel,
                            InitrdPath = prepared.InitrdPath,
                            RootDiskPath = prepared.DiskPath,
                            KernelCmdline = cmdline,
                            Cpus = cpus,
                            MemoryMb = memoryMb,
                            NestedVirtualization = options.NestedVirtualization,
                            Network = network,
                            Shares = shares.Devices,
                            LogId = prepared.Image.Description,
                        },
                        ct
                    )
                    .ConfigureAwait(false);
                return (prepared, vm, network, shares);
            }
            catch (VmBackendException e)
            {
                // OpenVMM binds forwarded ports while creating the VM. Name the port, rather than its socket error.
                if (network is not null && NetworkPlan.FindUnavailablePort(network) is { } taken)
                {
                    // Planned ports keep the order of the options, and taken is one of them.
                    int index = 0;
                    while (!network.Ports[index].Equals(taken))
                        index++;
                    bool wasPicked =
                        networkOptions is not null && networkOptions.Ports[index].Host == 0;
                    if (wasPicked && attempt < FreePortAttempts)
                    {
                        network = NetworkPlan.Create(networkOptions); // another process took the free port; pick again
                        continue;
                    }
                    throw new LinuxVmException(
                        $"Host port {NetworkPlan.Describe(taken)} is already in use, or reserved by Windows, so it can't be forwarded to guest port {taken.GuestPort}.",
                        e
                    );
                }
                throw new VmFailedException(e.Message, e.ConsoleTail);
            }
        }
    }

    /// <summary>Host port 0: tries before giving up when another process takes the chosen port first.</summary>
    const int FreePortAttempts = 3;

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

    /// <summary>
    /// An initramfs that holds the image is unpacked into RAM, and the kernel needs room to unpack it (SPEC section 7).
    /// With an EROFS disk only the agent is unpacked, and <paramref name="rootfsBytes"/> is 0.
    /// </summary>
    internal static void CheckMemory(int memoryMb, long rootfsBytes, string what)
    {
        long rootfsMb = (rootfsBytes + (1 << 20) - 1) >> 20;
        long needed = 2 * rootfsMb + 128;
        if (memoryMb < needed)
            throw new LinuxVmException(
                rootfsBytes == 0
                    ? $"{what} needs at least {needed} MB of memory. MemoryMb is {memoryMb}."
                    : $"{what} needs at least {needed} MB of memory ({rootfsMb} MB image, held twice while unpacking, plus 128 MB). MemoryMb is {memoryMb}."
            );
    }
}
