using MicroVM.OpenVmm;

namespace MicroVM;

/// <summary>The steps every VM start shares: check the host, prepare the image, create the VM (paused).</summary>
internal static class VmBoot
{
    public const string KernelCmdline = "console=ttyS0 panic=-1 quiet";

    /// <summary>Debugging aid: extra kernel arguments, e.g. "loglevel=7" to see boot messages despite "quiet".</summary>
    public const string DebugArgsVariable = "MICROVM_KERNEL_ARGS";

    /// <summary>Returns a created, not yet started VM. Maps internal failures to the public exceptions.</summary>
    public static async Task<(
        PreparedImage Image,
        IVmInstance Vm,
        VmNetwork? Network,
        SharePlan.Planned Shares
    )> CreateAsync(
        ImageRef image,
        int cpus,
        int memoryMb,
        NetworkOptions? networkOptions,
        IList<Share>? shareOptions,
        string cmdlineExtra,
        CancellationToken ct,
        RootfsFormat? format = null
    )
    {
        ArgumentNullException.ThrowIfNull(image);
        IHostPlatform host = HostPlatforms.Current;
        // Validate before any download.
        VmNetwork? network = NetworkPlan.Create(networkOptions);
        SharePlan.Planned shares = SharePlan.Create(shareOptions, host);
        if (cpus < 1)
            throw new ArgumentOutOfRangeException(
                nameof(cpus),
                cpus,
                "At least one CPU is needed."
            );
        if (memoryMb < 64)
            throw new ArgumentOutOfRangeException(
                nameof(memoryMb),
                memoryMb,
                "At least 64 MB of memory is needed."
            );

        HostCheck check = host.CheckHost();
        if (!check.CanRun)
            throw new HostNotSupportedException(check.Reason ?? "This host can't run VMs.");
        if (shares.Devices.Count > 0 && !check.Shares)
            throw new HostNotSupportedException("This host can't share folders with a VM.");

        RuntimeAssets assets = RuntimeAssets.Locate();
        PreparedImage prepared;
        try
        {
            using HttpClient http = RegistryClient.CreateHttpClient();
            ImagePipeline pipeline = new(
                new BlobStore(BlobStore.DefaultRoot),
                new ImageLimits(),
                http
            );
            byte[] init = await File.ReadAllBytesAsync(assets.Agent, ct).ConfigureAwait(false);
            prepared = await pipeline
                .PrepareAsync(image.Value, image.IsArchive, init, format ?? Format(), ct)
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

        string cmdline = string.Join(
            " ",
            new[]
            {
                KernelCmdline,
                cmdlineExtra,
                Environment.GetEnvironmentVariable(DebugArgsVariable),
            }.Where(s => !string.IsNullOrWhiteSpace(s))
        );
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
                    // Planned ports keep the order of the options.
                    int index = network.Ports.ToList().IndexOf(taken);
                    bool wasPicked =
                        networkOptions is not null && networkOptions.Ports[index].host == 0;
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
    /// Debugging and tests: "initramfs" boots the image from the initramfs, as in M1, instead of an EROFS disk.
    /// </summary>
    public const string RootfsVariable = "MICROVM_ROOTFS";

    static RootfsFormat Format() =>
        Environment.GetEnvironmentVariable(RootfsVariable) switch
        {
            null or "" or "erofs" => RootfsFormat.Erofs,
            "initramfs" => RootfsFormat.Initramfs,
            string other => throw new LinuxVmException(
                $"{RootfsVariable} is '{other}'; use 'erofs' or 'initramfs'."
            ),
        };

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
