namespace MicroVM.Hosting;

/// <summary>
/// One host folder shared with the guest over virtio-fs (SPEC section 10). <see cref="HostPath"/> is a full path
/// that <see cref="IHostPlatform.ResolveShareRoot"/> has checked. The guest mounts the device by <see cref="Tag"/>.
/// </summary>
internal sealed record VmShare(string Tag, string HostPath, bool ReadOnly);
