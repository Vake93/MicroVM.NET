using MicroVM.Hosting;
using MicroVM.Images;

namespace MicroVM.VmTests;

/// <summary>
/// Boots an image with the agent in shell mode (<c>microvm.shell</c> on the kernel command line) and exposes the
/// serial console.
/// </summary>
internal sealed class ShellVm : IAsyncDisposable
{
    public IVmInstance Instance { get; }
    public PreparedImage Image { get; }

    ShellVm(IVmInstance instance, PreparedImage image) => (Instance, Image) = (instance, image);

    /// <summary>No network or shares, whatever the options say.</summary>
    public static async Task<ShellVm> StartAsync(LinuxVmOptions options, CancellationToken ct)
    {
        (PreparedImage prepared, IVmInstance vm, _, _) = await VmBoot.CreateAsync(
            options with
            {
                Network = null,
                Shares = [],
            },
            ["microvm.shell"],
            null,
            ct
        );
        try
        {
            await vm.StartAsync(ct);
            return new ShellVm(vm, prepared);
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
