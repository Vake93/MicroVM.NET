using MicroVM.Hosting;

namespace MicroVM.OpenVmm;

/// <summary>Runs each VM in its own openvmm process, driven over gRPC (SPEC D1, section 6).</summary>
internal sealed class OpenVmmBackend(IHostPlatform host, string openVmmPath) : IVmBackend
{
    public async Task<IVmInstance> CreateAsync(
        Task<VmSpec> spec,
        string? tempDiskPath,
        CancellationToken ct
    ) =>
        await OpenVmmInstance
            .CreateAsync(host, openVmmPath, spec, tempDiskPath, ct)
            .ConfigureAwait(false);
}
