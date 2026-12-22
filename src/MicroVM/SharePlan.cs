using MicroVM.Agent.V1;
using MicroVM.Hosting;

namespace MicroVM;

/// <summary>Validates <see cref="LinuxVmOptions.Shares"/> and turns them into devices and guest mounts (SPEC section 10).</summary>
internal static class SharePlan
{
    public sealed record Planned(IReadOnlyList<VmShare> Devices, IReadOnlyList<Mount> Mounts)
    {
        public static readonly Planned None = new([], []);
    }

    public static Planned Create(IList<Share>? shares, IHostPlatform host)
    {
        if (shares is null || shares.Count == 0)
            return Planned.None;
        var devices = new List<VmShare>();
        var mounts = new List<Mount>();
        var guestPaths = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < shares.Count; i++)
        {
            var share = shares[i]
                ?? throw new ArgumentException($"Shares[{i}] is null.", nameof(shares));
            var guestPath = NormalizeGuestPath(share.GuestPath, i);
            if (!guestPaths.Add(guestPath))
                throw new ArgumentException(
                    $"Shares[{i}]: guest path {guestPath} is used by more than one share.",
                    nameof(shares)
                );
            string hostPath;
            try
            {
                hostPath = host.ResolveShareRoot(share.HostPath);
            }
            catch (ArgumentException e)
            {
                throw new ArgumentException($"Shares[{i}]: {e.Message}", nameof(shares), e);
            }
            var tag = $"s{i}";
            devices.Add(new VmShare(tag, hostPath, share.ReadOnly));
            mounts.Add(
                new Mount
                {
                    Kind = Mount.Types.Kind.Virtiofs,
                    Tag = tag,
                    GuestPath = guestPath,
                    ReadOnly = share.ReadOnly,
                }
            );
        }
        return new Planned(devices, mounts);
    }

    /// <summary>
    /// An absolute Linux path without empty or "." parts. ".." is rejected rather than resolved, so the mount
    /// point is exactly what the caller wrote. "/" is rejected: a share can't replace the image.
    /// </summary>
    internal static string NormalizeGuestPath(string? path, int index)
    {
        ArgumentException Bad(string why) =>
            new($"Shares[{index}]: guest path '{path}' {why}", "shares");

        if (string.IsNullOrEmpty(path))
            throw Bad("is empty.");
        if (path[0] != '/')
            throw Bad("must be absolute (start with /).");
        if (path.Contains('\0', StringComparison.Ordinal))
            throw Bad("contains a NUL character.");
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != ".")
            .ToList();
        if (parts.Contains(".."))
            throw Bad("must not contain '..'.");
        if (parts.Count == 0)
            throw Bad("can't be /: a share can't replace the image's root.");
        return "/" + string.Join('/', parts);
    }
}
