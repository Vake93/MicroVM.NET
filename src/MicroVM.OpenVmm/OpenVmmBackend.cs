using MicroVM.Hosting;

namespace MicroVM.OpenVmm;

/// <summary>Runs each VM in its own openvmm process, driven over gRPC (SPEC D1, section 6).</summary>
internal sealed class OpenVmmBackend(IHostPlatform host, string openVmmPath) : IVmBackend
{
    public HostCheck GetCapabilities() => host.CheckHost();

    public async Task<IVmInstance> CreateAsync(VmSpec spec, CancellationToken ct) =>
        await OpenVmmInstance.CreateAsync(host, openVmmPath, spec, ct).ConfigureAwait(false);
}
