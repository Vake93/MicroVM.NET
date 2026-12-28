namespace MicroVM.VmTests;

/// <summary>One VM shared by the tests of a class.</summary>
public abstract class VmFixture : IAsyncLifetime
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

    protected abstract LinuxVmOptions Options { get; }

    public async ValueTask InitializeAsync()
    {
        if (!LinuxVm.GetCapabilities().CanRun)
            return; // each test skips with the reason
        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(3));
        _vm = await LinuxVm.StartAsync(Options, cts.Token);
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (_vm is not null)
            await _vm.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>An alpine VM with no main process.</summary>
public sealed class AlpineVmFixture : VmFixture
{
    protected override LinuxVmOptions Options =>
        new()
        {
            Image = "alpine",
            StartMainProcess = false,
            MemoryMb = 512,
        };
}
