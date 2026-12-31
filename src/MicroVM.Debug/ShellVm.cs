using MicroVM.Agent;
using MicroVM.Hosting;

namespace MicroVM.Debug;

/// <summary>
/// Boots an image with the agent in shell mode: it runs the image's shell on the serial console, which this exposes. For
/// a guest whose agent doesn't start.
/// </summary>
internal sealed class ShellVm : IAsyncDisposable
{
    private ShellVm(IVmInstance instance) => Instance = instance;

    public IVmInstance Instance { get; }

    /// <summary>No network, shares or temporary disk, whatever the options say.</summary>
    public static async Task<ShellVm> StartAsync(LinuxVmOptions options, CancellationToken ct)
    {
        (_, IVmInstance vm, _, _) = await VmBoot
            .CreateAsync(
                options with
                {
                    Network = null,
                    Shares = [],
                    TempDisk = null,
                    KernelArguments = [AgentProtocol.ShellArgument, .. options.KernelArguments],
                },
                tempDiskPath: null,
                measurement: null,
                progress: null,
                ct
            )
            .ConfigureAwait(false);
        try
        {
            await vm.StartAsync(ct).ConfigureAwait(false);
            return new ShellVm(vm);
        }
        catch (Exception e)
        {
            await vm.DisposeAsync().ConfigureAwait(false);
            if (e is VmBackendException failure)
                throw VmBoot.ToPublic(failure);
            throw;
        }
    }

    public ValueTask DisposeAsync() => Instance.DisposeAsync();
}
