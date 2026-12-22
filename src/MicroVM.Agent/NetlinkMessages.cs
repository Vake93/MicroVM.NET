using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace MicroVM.Agent;

/// <summary>
/// Encodes the rtnetlink requests the agent sends to configure the guest network, and decodes the kernel's
/// acknowledgements. Pure code, so it is unit-tested on any host. Netlink headers are in host byte order
/// (little-endian on every architecture we target); addresses are in network order.
/// </summary>
internal static class NetlinkMessages
{
    const ushort RTM_NEWLINK = 16,
        RTM_NEWADDR = 20,
        RTM_NEWROUTE = 24;
    const ushort NLMSG_ERROR = 2;
    const ushort NLM_F_REQUEST = 0x1,
        NLM_F_ACK = 0x4,
        NLM_F_EXCL = 0x200,
        NLM_F_CREATE = 0x400;
    const byte AF_UNSPEC = 0,
        AF_INET = 2;
    const uint IFF_UP = 0x1;
    const ushort IFA_ADDRESS = 1,
        IFA_LOCAL = 2,
        IFA_BROADCAST = 4;
    const ushort RTA_OIF = 4,
        RTA_GATEWAY = 5;
    const byte RT_TABLE_MAIN = 254,
        RTPROT_BOOT = 3,
        RT_SCOPE_UNIVERSE = 0,
        RTN_UNICAST = 1;

    const int HeaderSize = 16;

    /// <summary>Sets a link up (RTM_NEWLINK with IFF_UP in both flags and change mask).</summary>
    public static byte[] LinkUp(int ifIndex, uint seq)
    {
        byte[] body = new byte[16]; // struct ifinfomsg
        body[0] = AF_UNSPEC;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), ifIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), IFF_UP); // ifi_flags
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), IFF_UP); // ifi_change
        return Message(RTM_NEWLINK, NLM_F_REQUEST | NLM_F_ACK, seq, body, []);
    }

    /// <summary>Adds an IPv4 address with its prefix and broadcast address (RTM_NEWADDR).</summary>
    public static byte[] AddAddress(int ifIndex, IPAddress address, int prefixLength, uint seq)
    {
        byte[] bytes = V4(address);
        byte[] body = new byte[8]; // struct ifaddrmsg
        body[0] = AF_INET;
        body[1] = checked((byte)prefixLength);
        body[3] = RT_SCOPE_UNIVERSE;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), ifIndex);
        uint host = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        byte[] broadcast = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(
            broadcast,
            prefixLength >= 32 ? host : host | (uint.MaxValue >> prefixLength)
        );
        return Message(
            RTM_NEWADDR,
            NLM_F_REQUEST | NLM_F_ACK | NLM_F_CREATE | NLM_F_EXCL,
            seq,
            body,
            [(IFA_LOCAL, bytes), (IFA_ADDRESS, bytes), (IFA_BROADCAST, broadcast)]
        );
    }

    /// <summary>Adds the IPv4 default route through a gateway on the given link (RTM_NEWROUTE).</summary>
    public static byte[] AddDefaultRoute(int ifIndex, IPAddress gateway, uint seq)
    {
        byte[] body = new byte[12]; // struct rtmsg
        body[0] = AF_INET;
        body[1] = 0; // rtm_dst_len: default route
        body[4] = RT_TABLE_MAIN;
        body[5] = RTPROT_BOOT;
        body[6] = RT_SCOPE_UNIVERSE;
        body[7] = RTN_UNICAST;
        byte[] oif = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(oif, ifIndex);
        return Message(
            RTM_NEWROUTE,
            NLM_F_REQUEST | NLM_F_ACK | NLM_F_CREATE | NLM_F_EXCL,
            seq,
            body,
            [(RTA_GATEWAY, V4(gateway)), (RTA_OIF, oif)]
        );
    }

    /// <summary>
    /// Finds the acknowledgement for <paramref name="seq"/> in a received buffer. Returns null if it isn't there,
    /// 0 for success, or a positive errno.
    /// </summary>
    public static int? ReadAck(ReadOnlySpan<byte> buffer, uint seq)
    {
        while (buffer.Length >= HeaderSize)
        {
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (length < HeaderSize || length > buffer.Length)
                throw new InvalidDataException($"Malformed netlink message of length {length}.");
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..]);
            uint msgSeq = BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]);
            if (type == NLMSG_ERROR && msgSeq == seq)
            {
                if (length < HeaderSize + 4)
                    throw new InvalidDataException("Truncated netlink error message.");
                return -BinaryPrimitives.ReadInt32LittleEndian(buffer[HeaderSize..]);
            }
            buffer = buffer[(int)Math.Min(Align(length), (uint)buffer.Length)..];
        }
        return null;
    }

    static byte[] Message(
        ushort type,
        ushort flags,
        uint seq,
        byte[] body,
        (ushort Type, byte[] Data)[] attributes
    )
    {
        int length = HeaderSize + (int)Align((uint)body.Length);
        foreach ((ushort Type, byte[] Data) a in attributes)
            length += (int)Align((uint)(4 + a.Data.Length));
        byte[] m = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(m, (uint)length);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(4), type);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(6), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(8), seq);
        // nlmsg_pid = 0: the kernel fills in our port id.
        body.CopyTo(m, HeaderSize);
        int offset = HeaderSize + (int)Align((uint)body.Length);
        foreach ((ushort attrType, byte[]? data) in attributes)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(offset), (ushort)(4 + data.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(offset + 2), attrType);
            data.CopyTo(m, offset + 4);
            offset += (int)Align((uint)(4 + data.Length));
        }
        return m;
    }

    static byte[] V4(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork
            ? address.GetAddressBytes()
            : throw new ArgumentException($"{address} is not an IPv4 address.", nameof(address));

    static uint Align(uint n) => (n + 3) & ~3u;
}
