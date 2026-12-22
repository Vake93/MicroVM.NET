namespace MicroVM;

/// <summary>
/// Debugging aid: boots an image with the agent in shell mode (<c>microvm.shell</c> on the kernel command line) and
/// exposes the serial console. Used by the Shell sample. Not part of the public API.
/// </summary>
internal sealed class ShellVm : IAsyncDisposable
{
    public IVmInstance Instance { get; }
    public PreparedImage Image { get; }

    ShellVm(IVmInstance instance, PreparedImage image) => (Instance, Image) = (instance, image);

    /// <summary>Uses the image, CPU, memory, runtime, kernel argument and rootfs options; no network or shares.</summary>
    public static async Task<ShellVm> StartAsync(LinuxVmOptions options, CancellationToken ct)
    {
        (PreparedImage prepared, IVmInstance vm, _, _) = await VmBoot
            .CreateAsync(options with { Network = null, Shares = [] }, ["microvm.shell"], ct)
            .ConfigureAwait(false);
        try
        {
            await vm.StartAsync(ct).ConfigureAwait(false);
            return new ShellVm(vm, prepared);
        }
        catch (VmBackendException e)
        {
            await vm.DisposeAsync().ConfigureAwait(false);
            throw new VmFailedException(e.Message, e.ConsoleTail);
        }
        catch
        {
            await vm.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync() => Instance.DisposeAsync();
}
