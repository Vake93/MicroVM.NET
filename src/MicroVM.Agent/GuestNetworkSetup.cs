using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// Configures the guest network directly over rtnetlink, with no DHCP client (SPEC section 8), and writes the
/// image's /etc/resolv.conf, /etc/hosts and /etc/hostname the way Docker does.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class GuestNetworkSetup
{
    private const int ARPHRD_ETHER = 1;

    /// <summary>Brings up loopback, and the NIC if <paramref name="network"/> is set. Writes the name files.</summary>
    public static void Configure(Network? network, string hostname, string root)
    {
        // As in Docker, every user may listen on ports below 1024 and ping.
        File.WriteAllText("/proc/sys/net/ipv4/ip_unprivileged_port_start", "0");
        File.WriteAllText("/proc/sys/net/ipv4/ping_group_range", "0 2147483647");

        using NetlinkSocket nl = new();
        nl.Request(seq => NetlinkMessages.LinkUp(IfIndex("lo"), seq), "set lo up");

        IPAddress? guest = null;
        StringBuilder extraHosts = new();
        if (network is not null)
        {
            (IPAddress address, int prefix) = ParseCidr(network.AddressCidr);
            IPAddress gateway = ParseV4(network.Gateway, "gateway");
            IPAddress[] dns = [.. network.DnsServers.Select(d => ParseV4(d, "DNS server"))];
            string nic = FindEthernet();
            int index = IfIndex(nic);
            nl.Request(seq => NetlinkMessages.LinkUp(index, seq), $"set {nic} up");
            nl.Request(
                seq => NetlinkMessages.AddAddress(index, address, prefix, seq),
                $"add {address}/{prefix} to {nic}"
            );
            nl.Request(
                seq => NetlinkMessages.AddDefaultRoute(index, gateway, seq),
                $"add the default route via {gateway}"
            );
            foreach (HostEntry entry in network.ExtraHosts)
                extraHosts.Append(
                    CultureInfo.InvariantCulture,
                    $"{ParseHostAddress(entry)}\t{ValidHostName(entry.Name)}\n"
                );
            WriteEtcFile(root, "resolv.conf", string.Concat(dns.Select(d => $"nameserver {d}\n")));
            guest = address;
        }

        string name = hostname.Length > 0 ? hostname : "localhost";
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
    private static string FindEthernet()
    {
        foreach (
            string dir in Directory.GetDirectories("/sys/class/net").Order(StringComparer.Ordinal)
        )
        {
            string type = File.ReadAllText(Path.Combine(dir, "type")).Trim();
            if (type == ARPHRD_ETHER.ToString(CultureInfo.InvariantCulture))
                return Path.GetFileName(dir);
        }
        throw Error("The VM has no network device.");
    }

    private static int IfIndex(string name)
    {
        string path = $"/sys/class/net/{name}/ifindex";
        if (!File.Exists(path))
            throw Error($"Network interface '{name}' does not exist.");
        return int.Parse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture);
    }

    private static (IPAddress Address, int Prefix) ParseCidr(string cidr)
    {
        int slash = cidr.IndexOf('/', StringComparison.Ordinal);
        if (
            slash < 0
            || !int.TryParse(cidr.AsSpan(slash + 1), CultureInfo.InvariantCulture, out int prefix)
            || prefix is < 1 or > 32
        )
            throw Error($"Invalid address '{cidr}'; expected a.b.c.d/prefix.");
        return (ParseV4(cidr[..slash], "address"), prefix);
    }

    private static IPAddress ParseHostAddress(HostEntry entry) =>
        IPAddress.TryParse(entry.Address, out IPAddress? a)
            ? a
            : throw Error($"Invalid address '{entry.Address}' for host name '{entry.Name}'.");

    /// <summary>Letters, digits, '-' and '.' only: the name goes into /etc/hosts verbatim.</summary>
    private static string ValidHostName(string name) =>
        name.Length is > 0 and <= 253
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.')
            ? name
            : throw Error($"Invalid host name '{name}'.");

    private static IPAddress ParseV4(string text, string what) =>
        IPAddress.TryParse(text, out IPAddress? a) && a.AddressFamily == AddressFamily.InterNetwork
            ? a
            : throw Error($"Invalid {what} '{text}'; expected an IPv4 address.");

    /// <summary>
    /// Replaces a file in the image's /etc. A symlink there (e.g. resolv.conf to systemd-resolved's stub) is
    /// replaced too, as Docker does, rather than written through. /etc itself may be a symlink inside the image.
    /// </summary>
    private static void WriteEtcFile(string root, string name, string content)
    {
        string failure = $"Could not write /etc/{name} in the image";
        int etc = ImageFolder.OpenOrCreate(root, "/etc", failure);
        try
        {
            string path = $"/proc/self/fd/{etc}/{name}";
            string temp = path + ".microvm-tmp";
            File.Delete(temp);
            FileStreamOptions createOnly = new() // which doesn't follow a symlink
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
            };
            using (StreamWriter file = new(temp, createOnly))
                file.Write(content);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw Error($"{failure}: {e.Message}");
        }
        finally
        {
            Native.close(etc);
        }
    }

    private static AgentException Error(string message) => new(message);
}
