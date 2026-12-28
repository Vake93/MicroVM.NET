using System.Buffers.Binary;
using MicroVM.Agent;

namespace MicroVM.UnitTests.Agent;

/// <summary>rtnetlink encoding, checked field by field against the kernel's struct layouts.</summary>
public class NetlinkMessagesTests
{
    private static uint U32(byte[] m, int at) =>
        BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(at));

    private static ushort U16(byte[] m, int at) =>
        BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(at));

    [Fact]
    public void LinkUpSetsIffUpInFlagsAndChangeMask()
    {
        byte[] m = NetlinkMessages.LinkUp(ifIndex: 2, seq: 7);
        Assert.Equal(32, m.Length);
        Assert.Equal(32u, U32(m, 0)); // nlmsg_len
        Assert.Equal(16, U16(m, 4)); // RTM_NEWLINK
        Assert.Equal(0x1 | 0x4, U16(m, 6)); // NLM_F_REQUEST | NLM_F_ACK
        Assert.Equal(7u, U32(m, 8)); // seq
        Assert.Equal(0u, U32(m, 12)); // pid
        Assert.Equal(0, m[16]); // AF_UNSPEC
        Assert.Equal(2u, U32(m, 20)); // ifi_index
        Assert.Equal(1u, U32(m, 24)); // ifi_flags = IFF_UP
        Assert.Equal(1u, U32(m, 28)); // ifi_change = IFF_UP
    }

    [Fact]
    public void AddAddressCarriesLocalAddressAndBroadcast()
    {
        byte[] m = NetlinkMessages.AddAddress(3, IPAddress.Parse("192.168.127.2"), 24, seq: 9);
        Assert.Equal(16 + 8 + 3 * 8, m.Length);
        Assert.Equal((uint)m.Length, U32(m, 0));
        Assert.Equal(20, U16(m, 4)); // RTM_NEWADDR
        Assert.Equal(0x1 | 0x4 | 0x400 | 0x200, U16(m, 6)); // REQUEST | ACK | CREATE | EXCL
        Assert.Equal(2, m[16]); // AF_INET
        Assert.Equal(24, m[17]); // prefix length
        Assert.Equal(0, m[19]); // RT_SCOPE_UNIVERSE
        Assert.Equal(3u, U32(m, 20)); // ifa_index

        Assert.Equal(8, U16(m, 24)); // rta_len
        Assert.Equal(2, U16(m, 26)); // IFA_LOCAL
        Assert.Equal(new byte[] { 192, 168, 127, 2 }, m[28..32]);
        Assert.Equal(1, U16(m, 34)); // IFA_ADDRESS
        Assert.Equal(new byte[] { 192, 168, 127, 2 }, m[36..40]);
        Assert.Equal(4, U16(m, 42)); // IFA_BROADCAST
        Assert.Equal(new byte[] { 192, 168, 127, 255 }, m[44..48]);
    }

    [Fact]
    public void AddDefaultRouteHasGatewayAndOutputInterface()
    {
        byte[] m = NetlinkMessages.AddDefaultRoute(3, IPAddress.Parse("10.0.0.1"), seq: 11);
        Assert.Equal(16 + 12 + 8 + 8, m.Length);
        Assert.Equal(24, U16(m, 4)); // RTM_NEWROUTE
        Assert.Equal(2, m[16]); // AF_INET
        Assert.Equal(0, m[17]); // dst_len 0 = default
        Assert.Equal(254, m[20]); // RT_TABLE_MAIN
        Assert.Equal(3, m[21]); // RTPROT_BOOT
        Assert.Equal(0, m[22]); // RT_SCOPE_UNIVERSE
        Assert.Equal(1, m[23]); // RTN_UNICAST
        Assert.Equal(5, U16(m, 30)); // RTA_GATEWAY
        Assert.Equal(new byte[] { 10, 0, 0, 1 }, m[32..36]);
        Assert.Equal(4, U16(m, 38)); // RTA_OIF
        Assert.Equal(3u, U32(m, 40));
    }

    [Fact]
    public void Ipv6AddressesAreRejected()
    {
        Assert.Throws<ArgumentException>(() =>
            NetlinkMessages.AddAddress(1, IPAddress.IPv6Loopback, 64, 1)
        );
    }

    private static byte[] Ack(uint seq, int error)
    {
        byte[] m = new byte[36]; // header + errno + the echoed request header
        BinaryPrimitives.WriteUInt32LittleEndian(m, 36);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(4), 2); // NLMSG_ERROR
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(8), seq);
        BinaryPrimitives.WriteInt32LittleEndian(m.AsSpan(16), error);
        return m;
    }

    [Fact]
    public void ReadAckFindsSuccessAndErrno()
    {
        Assert.Equal(0, NetlinkMessages.ReadAck(Ack(5, 0), 5));
        Assert.Equal(17, NetlinkMessages.ReadAck(Ack(5, -17), 5)); // EEXIST
        Assert.Null(NetlinkMessages.ReadAck(Ack(4, 0), 5)); // another request's reply
        Assert.Equal(0, NetlinkMessages.ReadAck([.. Ack(4, -1), .. Ack(5, 0)], 5)); // several in one read
    }

    [Fact]
    public void ReadAckRejectsMalformedLengths()
    {
        byte[] m = Ack(1, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(m, 400);
        Assert.Throws<InvalidDataException>(() => NetlinkMessages.ReadAck(m, 1));
    }
}
