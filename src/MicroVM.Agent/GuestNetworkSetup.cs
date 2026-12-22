using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Grpc.Core;

namespace MicroVM.Agent;

/// <summary>
/// Configures the guest network directly over rtnetlink, with no DHCP client (SPEC section 8), and writes the
/// image's /etc/resolv.conf, /etc/hosts and /etc/hostname the way Docker does.
/// </summary>
[SupportedOSPlatform("linux")]
internal static unsafe partial class GuestNetworkSetup
{
    const int AF_NETLINK = 16,
        SOCK_RAW = 3,
        SOCK_CLOEXEC = 0x80000,
        NETLINK_ROUTE = 0,
        SOL_SOCKET = 1,
        SO_RCVTIMEO = 20;
    const int ARPHRD_ETHER = 1;

    /// <summary>Brings up loopback, and the NIC if <paramref name="network"/> is set. Writes the name files.</summary>
    public static void Configure(V1.Network? network, string hostname, string root)
    {
        using var nl = new NetlinkSocket();
        nl.Request(seq => NetlinkMessages.LinkUp(IfIndex("lo"), seq), "set lo up");

        IPAddress? guest = null;
        var extraHosts = new StringBuilder();
        if (network is not null)
        {
            var (address, prefix) = ParseCidr(network.AddressCidr);
            var gateway = ParseV4(network.Gateway, "gateway");
            var dns = network.DnsServers.Select(d => ParseV4(d, "DNS server")).ToList();
            var nic = FindEthernet();
            var index = IfIndex(nic);
            nl.Request(seq => NetlinkMessages.LinkUp(index, seq), $"set {nic} up");
            nl.Request(
                seq => NetlinkMessages.AddAddress(index, address, prefix, seq),
                $"add {address}/{prefix} to {nic}"
            );
            nl.Request(
                seq => NetlinkMessages.AddDefaultRoute(index, gateway, seq),
                $"add the default route via {gateway}"
            );
            foreach (var entry in network.ExtraHosts)
                extraHosts.Append(
                    CultureInfo.InvariantCulture,
                    $"{ParseHostAddress(entry)}\t{ValidHostName(entry.Name)}\n"
                );
            WriteEtcFile(root, "resolv.conf", string.Concat(dns.Select(d => $"nameserver {d}\n")));
            guest = address;
        }

        var name = hostname.Length > 0 ? hostname : "localhost";
        WriteEtcFile(
            root,
            "hosts",
            "127.0.0.1\tlocalhost\n"
                + "::1\tlocalhost ip6-localhost ip6-loopback\n"
                + $"{guest?.ToString() ?? "127.0.1.1"}\t{name}\n"
                + extraHosts
        );
        WriteEtcFile(root, "hostname", name + "\n");
    }

    /// <summary>The first Ethernet interface: virtio-net has no stable name without udev.</summary>
    static string FindEthernet()
    {
        foreach (
            var dir in Directory.GetDirectories("/sys/class/net").Order(StringComparer.Ordinal)
        )
        {
            var type = File.ReadAllText(Path.Combine(dir, "type")).Trim();
            if (type == ARPHRD_ETHER.ToString(System.Globalization.CultureInfo.InvariantCulture))
                return Path.GetFileName(dir);
        }
        throw Error(StatusCode.FailedPrecondition, "The VM has no network device.");
    }

    static int IfIndex(string name)
    {
        var path = $"/sys/class/net/{name}/ifindex";
        if (!File.Exists(path))
            throw Error(
                StatusCode.FailedPrecondition,
                $"Network interface '{name}' does not exist."
            );
        return int.Parse(
            File.ReadAllText(path).Trim(),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    static (IPAddress Address, int Prefix) ParseCidr(string cidr)
    {
        var slash = cidr.IndexOf('/', StringComparison.Ordinal);
        if (
            slash < 0
            || !int.TryParse(
                cidr.AsSpan(slash + 1),
                System.Globalization.CultureInfo.InvariantCulture,
                out var prefix
            )
            || prefix is < 1 or > 32
        )
            throw Error(
                StatusCode.InvalidArgument,
                $"Invalid address '{cidr}'; expected a.b.c.d/prefix."
            );
        return (ParseV4(cidr[..slash], "address"), prefix);
    }

    static IPAddress ParseHostAddress(V1.HostEntry entry) =>
        IPAddress.TryParse(entry.Address, out var a)
            ? a
            : throw Error(
                StatusCode.InvalidArgument,
                $"Invalid address '{entry.Address}' for host name '{entry.Name}'."
            );

    /// <summary>Letters, digits, '-' and '.' only: the name goes into /etc/hosts verbatim.</summary>
    static string ValidHostName(string name) =>
        name.Length is > 0 and <= 253
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.')
            ? name
            : throw Error(StatusCode.InvalidArgument, $"Invalid host name '{name}'.");

    static IPAddress ParseV4(string text, string what) =>
        IPAddress.TryParse(text, out var a)
        && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? a
            : throw Error(
                StatusCode.InvalidArgument,
                $"Invalid {what} '{text}'; expected an IPv4 address."
            );

    /// <summary>
    /// Replaces a file in the image's /etc. A symlink there (e.g. resolv.conf to systemd-resolved's stub) is
    /// replaced too, as Docker does, rather than written through.
    /// </summary>
    static void WriteEtcFile(string root, string name, string content)
    {
        var etc = Path.Combine(root, "etc");
        Directory.CreateDirectory(etc);
        var path = Path.Combine(etc, name);
        var info = new FileInfo(path);
        if (info.LinkTarget is not null)
            info.Delete();
        else if (Directory.Exists(path))
            throw Error(StatusCode.FailedPrecondition, $"The image's /etc/{name} is a directory.");
        var temp = path + ".microvm-tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    static RpcException Error(StatusCode code, string message) => new(new Status(code, message));

    /// <summary>One rtnetlink socket; each request waits for its acknowledgement.</summary>
    sealed class NetlinkSocket : IDisposable
    {
        readonly int _fd;
        uint _seq;

        public NetlinkSocket()
        {
            _fd = socket(AF_NETLINK, SOCK_RAW | SOCK_CLOEXEC, NETLINK_ROUTE);
            if (_fd < 0)
                throw Error(
                    StatusCode.Internal,
                    $"netlink socket failed: errno {Marshal.GetLastPInvokeError()}."
                );
            var timeout = new Timeval { Seconds = 5 }; // the kernel answers at once; never hang Configure
            if (setsockopt(_fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, (uint)sizeof(Timeval)) != 0)
                throw Error(
                    StatusCode.Internal,
                    $"netlink setsockopt failed: errno {Marshal.GetLastPInvokeError()}."
                );
        }

        public void Request(Func<uint, byte[]> build, string what)
        {
            var seq = ++_seq;
            var message = build(seq);
            fixed (byte* p = message)
            {
                if (send(_fd, p, (nuint)message.Length, 0) != message.Length)
                    throw Error(
                        StatusCode.Internal,
                        $"Could not {what}: netlink send failed, errno {Marshal.GetLastPInvokeError()}."
                    );
            }
            var buffer = new byte[8192];
            while (true)
            {
                nint n;
                fixed (byte* p = buffer)
                    n = recv(_fd, p, (nuint)buffer.Length, 0);
                if (n < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == Native.EINTR)
                        continue;
                    throw Error(
                        StatusCode.Internal,
                        $"Could not {what}: no netlink reply, errno {errno}."
                    );
                }
                if (NetlinkMessages.ReadAck(buffer.AsSpan(0, (int)n), seq) is { } error)
                {
                    if (error != 0)
                        throw Error(StatusCode.Internal, $"Could not {what}: errno {error}.");
                    return;
                }
            }
        }

        public void Dispose() => close(_fd);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Timeval
    {
        public long Seconds;
        public long Microseconds;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int socket(int domain, int type, int protocol);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsockopt(int fd, int level, int name, void* value, uint length);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint send(int fd, byte* buf, nuint len, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial nint recv(int fd, byte* buf, nuint len, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int close(int fd);
}
