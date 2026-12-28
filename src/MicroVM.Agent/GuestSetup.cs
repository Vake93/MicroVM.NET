namespace MicroVM.Agent;

/// <summary>Sets the machine up as Configure asks: clock, hostname, KVM, network, shares and host commands, in that order.</summary>
[SupportedOSPlatform("linux")]
internal static class GuestSetup
{
    public static void Apply(ConfigureRequest request)
    {
        if (request.UnixTimeNanos > 0)
            SetClock(request.UnixTimeNanos);
        if (request.Hostname.Length > 0)
            SetHostname(request.Hostname);
        if (request.Kvm)
            OpenKvm();
        ProtectLinks();
        GuestNetworkSetup.Configure(request.Network, request.Hostname, Launcher.Root);
        // After the /etc files, so a share mounted over /etc shows the caller's files, not ours.
        GuestShares.Mount(request.Mounts, Launcher.Root);
        // Last, so a share at /var/run, often a symlink to /run, does not hide them.
        HostCommands.SetUp(request.HostCommands, Launcher.Root);
    }

    /// <summary>
    /// As systemd does, and so most Docker hosts: links that another user left in a shared folder such as /tmp don't
    /// redirect root. The kernel's default is off.
    /// </summary>
    private static void ProtectLinks()
    {
        File.WriteAllText("/proc/sys/fs/protected_symlinks", "1");
        File.WriteAllText("/proc/sys/fs/protected_hardlinks", "1");
    }

    private static unsafe void SetClock(long unixNanos)
    {
        Native.Timespec ts = new()
        {
            Seconds = unixNanos / 1_000_000_000,
            Nanoseconds = unixNanos % 1_000_000_000,
        };
        if (Native.clock_settime(Native.CLOCK_REALTIME, &ts) != 0)
            throw new AgentException($"clock_settime: {Native.ErrnoText(Native.Errno)}");
    }

    /// <summary>Lets images that run as a non-root user use /dev/kvm. The image's /dev is the same devtmpfs.</summary>
    private static void OpenKvm()
    {
        const string Kvm = "/dev/kvm";
        if (!File.Exists(Kvm))
            throw new AgentException(
                "Nested virtualization was requested, but the guest kernel has no /dev/kvm (VT-x or AMD-V not exposed to the guest?)."
            );
        File.SetUnixFileMode(
            Kvm,
            UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupWrite
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherWrite
        );
    }

    private static unsafe void SetHostname(string name)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(name);
        if (bytes.Length > 64 || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            throw new AgentException($"Invalid hostname '{name}'.");
        fixed (byte* p = bytes)
        {
            if (Native.sethostname(p, (nuint)bytes.Length) != 0)
                throw new AgentException($"sethostname: {Native.ErrnoText(Native.Errno)}");
        }
    }
}
