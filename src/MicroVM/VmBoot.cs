using MicroVM.Hosting;
using MicroVM.Images;
using MicroVM.OpenVmm;

namespace MicroVM;

/// <summary>The steps every VM start shares: check the host, prepare the image, create the VM (paused).</summary>
internal static class VmBoot
{
    public const string KernelCmdline = "console=ttyS0 panic=-1 quiet";

    /// <summary>Debugging aid: extra kernel arguments, e.g. "loglevel=7" to see boot messages despite "quiet".</summary>
    public const string DebugArgsVariable = "MICROVM_KERNEL_ARGS";

    /// <summary>Returns a created, not yet started VM. Maps internal failures to the public exceptions.</summary>
    public static async Task<(PreparedImage Image, IVmInstance Vm)> CreateAsync(
        ImageRef image,
        int cpus,
        int memoryMb,
        string cmdlineExtra,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(image);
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

        var host = HostPlatforms.Current;
        var check = host.CheckHost();
        if (!check.CanRun)
            throw new HostNotSupportedException(check.Reason ?? "This host can't run VMs.");

        var assets = RuntimeAssets.Locate();
        PreparedImage prepared;
        try
        {
            using var http = RegistryClient.CreateHttpClient();
            var pipeline = new ImagePipeline(
                new BlobStore(BlobStore.DefaultRoot),
                new ImageLimits(),
                http
            );
            var init = await File.ReadAllBytesAsync(assets.Agent, ct).ConfigureAwait(false);
            prepared = await pipeline
                .PrepareInitramfsAsync(image.Value, image.IsArchive, init, ct)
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

        try
        {
            var vm = await new OpenVmmBackend(host, assets.OpenVmm)
                .CreateAsync(
                    new VmSpec
                    {
                        KernelPath = assets.Kernel,
                        InitrdPath = prepared.InitrdPath,
                        KernelCmdline = string.Join(
                            " ",
                            new[]
                            {
                                KernelCmdline,
                                cmdlineExtra,
                                Environment.GetEnvironmentVariable(DebugArgsVariable),
                            }.Where(s => !string.IsNullOrWhiteSpace(s))
                        ),
                        Cpus = cpus,
                        MemoryMb = memoryMb,
                        LogId = prepared.Image.Description,
                    },
                    ct
                )
                .ConfigureAwait(false);
            return (prepared, vm);
        }
        catch (VmBackendException e)
        {
            throw new VmFailedException(e.Message, e.ConsoleTail);
        }
    }

    /// <summary>The initramfs holds the whole image in RAM, and the kernel needs room to unpack it (SPEC section 7).</summary>
    internal static void CheckMemory(int memoryMb, long rootfsBytes, string what)
    {
        var rootfsMb = (rootfsBytes + (1 << 20) - 1) >> 20;
        var needed = 2 * rootfsMb + 128;
        if (memoryMb < needed)
            throw new LinuxVmException(
                $"{what} needs at least {needed} MB of memory ({rootfsMb} MB image, held twice while unpacking, plus 128 MB). MemoryMb is {memoryMb}."
            );
    }
}
