namespace MicroVM.VmTests;

/// <summary>One alpine VM, no main process, shared by the tests of a class.</summary>
public sealed class AlpineVmFixture : IAsyncLifetime
{
    private LinuxVm? _vm;

    /// <summary>The VM, or a skip (a failure where a hypervisor is required) when the host can't run one.</summary>
    public LinuxVm Vm
    {
        get
        {
            VmTest.RequireHypervisor();
            return _vm ?? throw new InvalidOperationException("The shared VM did not start.");
        }
    }

    public async ValueTask InitializeAsync()
    {
        if (!LinuxVm.GetCapabilities().CanRun)
            return; // each test skips with the reason
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        _vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                MemoryMb = 512,
            },
            cts.Token
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (_vm is not null)
            await _vm.DisposeAsync();
    }
}
