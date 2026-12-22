using MicroVM.Agent.V1;

namespace MicroVM;

/// <summary>
/// Turns <see cref="LinuxVmOptions.Shares"/> into devices and guest mounts (SPEC section 10). The shares must have
/// passed <see cref="LinuxVmOptions.Validate"/>; this adds the checks that need the host: its folder rules.
/// </summary>
internal static class SharePlan
{
    public sealed record Planned(IReadOnlyList<VmShare> Devices, IReadOnlyList<Mount> Mounts)
    {
        public static readonly Planned None = new([], []);
    }

    public static Planned Create(IList<Share> shares, IHostPlatform host)
    {
        if (shares.Count == 0)
            return Planned.None;
        VmShare[] devices = new VmShare[shares.Count];
        Mount[] mounts = new Mount[shares.Count];
        for (int i = 0; i < shares.Count; i++)
        {
            Share share = shares[i];
            string guestPath = Share.NormalizeGuestPath(share.GuestPath, i);
            string hostPath;
            try
            {
                hostPath = host.ResolveShareRoot(share.HostPath);
            }
            catch (ArgumentException e)
            {
                throw new ArgumentException($"Shares[{i}]: {e.Message}", nameof(shares), e);
            }
            string tag = $"s{i}";
            devices[i] = new VmShare(tag, hostPath, share.ReadOnly);
            mounts[i] = new Mount
            {
                Kind = Mount.Types.Kind.Virtiofs,
                Tag = tag,
                GuestPath = guestPath,
                ReadOnly = share.ReadOnly,
            };
        }
        return new Planned(devices, mounts);
    }
}
