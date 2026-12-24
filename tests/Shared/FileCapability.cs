using System.Buffers.Binary;

namespace MicroVM.Tests;

/// <summary>The value of a <c>security.capability</c> extended attribute.</summary>
internal static class FileCapability
{
    /// <summary>
    /// vfs_cap_data revision 2 with the effective flag and these capability numbers permitted, as
    /// <c>setcap cap+ep</c> writes it.
    /// </summary>
    public static byte[] Permitted(params int[] capabilities)
    {
        ulong permitted = 0;
        foreach (int capability in capabilities)
            permitted |= 1UL << capability;
        byte[] data = new byte[20]; // magic, then permitted and inheritable for each half of the 64 bits
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x02000001);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)permitted);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), (uint)(permitted >> 32));
        return data;
    }
}
