using MicroVM.Hosting;
using MicroVM.Images;
using MicroVM.OpenVmm;

namespace MicroVM;

/// <summary>
/// M1 only: boots an image with the temporary shell init and exposes the serial console. Used by the Shell sample and
/// the M1 VM tests. M2 replaces it with LinuxVm and the agent.
/// </summary>
internal sealed class ShellVm : IAsyncDisposable
{
    public const string KernelCmdline = "console=ttyS0 panic=-1 quiet";

    public IVmInstance Instance { get; }
    public PreparedImage Image { get; }

    ShellVm(IVmInstance instance, PreparedImage image) => (Instance, Image) = (instance, image);

    public static async Task<ShellVm> StartAsync(ImageRef image, int cpus, int memoryMb, CancellationToken ct)
    {
        var host = HostPlatforms.Current;
        var check = host.CheckHost();
        if (!check.CanRun) throw new HostNotSupportedException(check.Reason ?? "This host can't run VMs.");
        if (cpus < 1) throw new ArgumentOutOfRangeException(nameof(cpus), "At least one CPU is needed.");

        var assets = RuntimeAssets.Locate();
        PreparedImage prepared;
        try
        {
            using var http = RegistryClient.CreateHttpClient();
            var pipeline = new ImagePipeline(new BlobStore(BlobStore.DefaultRoot), new ImageLimits(), http);
            prepared = await pipeline.PrepareInitramfsAsync(image.Value, image.IsArchive, await File.ReadAllBytesAsync(assets.Agent, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (ImagePipelineException e)
        {
            throw new ImageException(e.Message, e);
        }
        catch (HttpRequestException e)
        {
            throw new ImageException($"Could not reach the registry for {image.Value}: {e.Message}", e);
        }

        CheckMemory(memoryMb, prepared.RootfsBytes, prepared.Image.Description);

        IVmInstance? vm = null;
        try
        {
            vm = await new OpenVmmBackend(host, assets.OpenVmm).CreateAsync(new VmSpec
            {
                KernelPath = assets.Kernel,
                InitrdPath = prepared.InitrdPath,
                KernelCmdline = KernelCmdline,
                Cpus = cpus,
                MemoryMb = memoryMb,
                LogId = prepared.Image.Description,
            }, ct).ConfigureAwait(false);
            await vm.StartAsync(ct).ConfigureAwait(false);
            return new ShellVm(vm, prepared);
        }
        catch (VmBackendException e)
        {
            if (vm is not null) await vm.DisposeAsync().ConfigureAwait(false);
            throw new VmFailedException(e.Message, e.ConsoleTail);
        }
        catch
        {
            if (vm is not null) await vm.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The initramfs holds the whole image in RAM, and the kernel needs room to unpack it (SPEC section 7).</summary>
    internal static void CheckMemory(int memoryMb, long rootfsBytes, string what)
    {
        var rootfsMb = (rootfsBytes + (1 << 20) - 1) >> 20;
        var needed = 2 * rootfsMb + 128;
        if (memoryMb < needed)
            throw new LinuxVmException($"{what} needs at least {needed} MB of memory ({rootfsMb} MB image, held twice while unpacking, plus 128 MB). MemoryMb is {memoryMb}.");
    }

    public ValueTask DisposeAsync() => Instance.DisposeAsync();
}
