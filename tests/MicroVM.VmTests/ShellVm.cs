using MicroVM.Hosting;

namespace MicroVM.VmTests;

/// <summary>
/// Boots an image with the agent in shell mode (<c>microvm.shell</c> on the kernel command line) and exposes the
/// serial console.
/// </summary>
internal sealed class ShellVm : IAsyncDisposable
{
    public IVmInstance Instance { get; }

    ShellVm(IVmInstance instance) => Instance = instance;

    /// <summary>No network or shares, whatever the options say.</summary>
    public static async Task<ShellVm> StartAsync(LinuxVmOptions options, CancellationToken ct)
    {
        (_, IVmInstance vm, _, _) = await VmBoot.CreateAsync(
            options with
            {
                Network = null,
                Shares = [],
            },
            ["microvm.shell"],
            tempDiskPath: null,
            measurement: null,
            ct
        );
        try
        {
            await vm.StartAsync(ct);
            return new ShellVm(vm);
        }
        catch (VmBackendException e)
        {
            await vm.DisposeAsync();
            throw VmBoot.ToPublic(e);
        }
        catch
        {
            await vm.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => Instance.DisposeAsync();
}
