using System.Globalization;

namespace MicroVM.Tests;

/// <summary>
/// Writes tar headers byte by byte. <see cref="System.Formats.Tar.TarWriter"/> encodes PAX values as UTF-8, so it
/// can't write the binary extended attributes real layers carry, such as file capabilities.
/// </summary>
internal static class RawTar
{
    /// <summary>A regular file with extended attributes: a PAX header with SCHILY.xattr records, then the entry.</summary>
    public static void WriteFile(
        Stream tar,
        string name,
        byte[] content,
        int mode,
        IEnumerable<(string Name, byte[] Value)> xattrs,
        int uid = 0,
        int gid = 0
    )
    {
        using MemoryStream records = new();
        foreach ((string xName, byte[] value) in xattrs)
            WriteRecord(records, "SCHILY.xattr." + xName, value);
        byte[] pax = records.ToArray();
        WriteHeader(tar, "PaxHeaders/" + name, (byte)'x', 0x1A4, pax.Length, 0, 0);
        WriteData(tar, pax);
        WriteHeader(tar, name, (byte)'0', mode, content.Length, uid, gid);
        WriteData(tar, content);
    }

    /// <summary>An empty sparse file (type 'S', as `tar --sparse` writes), which TarReader doesn't support.</summary>
    public static void WriteSparseFile(Stream tar, string name) =>
        WriteHeader(tar, name, (byte)'S', 0x1A4, 0, 0, 0);

    /// <summary>The two zero blocks that end an archive.</summary>
    public static void WriteEnd(Stream tar) => tar.Write(new byte[1024]);

    /// <summary>"%d %s=%s\n", where the length counts itself.</summary>
    private static void WriteRecord(Stream s, string key, byte[] value)
    {
        byte[] k = Encoding.UTF8.GetBytes(key);
        int body = 1 + k.Length + 1 + value.Length + 1; // ' ' key '=' value '\n'
        int length = body + 1;
        while (length.ToString(CultureInfo.InvariantCulture).Length + body != length)
            length++;
        s.Write(Encoding.ASCII.GetBytes(length.ToString(CultureInfo.InvariantCulture) + " "));
        s.Write(k);
        s.WriteByte((byte)'=');
        s.Write(value);
        s.WriteByte((byte)'\n');
    }

    private static void WriteHeader(
        Stream s,
        string name,
        byte type,
        int mode,
        long size,
        int uid,
        int gid
    )
    {
        byte[] h = new byte[512];
        byte[] n = Encoding.UTF8.GetBytes(name);
        if (n.Length > 100)
            throw new ArgumentException("Name too long for a plain ustar header.", nameof(name));
        n.CopyTo(h, 0);
        Octal(h, 100, 8, mode);
        Octal(h, 108, 8, uid);
        Octal(h, 116, 8, gid);
        Octal(h, 124, 12, size);
        Octal(
            h,
            136,
            12,
            new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero).ToUnixTimeSeconds()
        );
        h[156] = type;
        "ustar\0"u8.CopyTo(h.AsSpan(257));
        "00"u8.CopyTo(h.AsSpan(263));
        for (int i = 148; i < 156; i++)
            h[i] = (byte)' ';
        int sum = h.Sum(b => b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(h, 148);
        s.Write(h);
    }

    private static void Octal(byte[] h, int at, int width, long value) =>
        Encoding
            .ASCII.GetBytes(Convert.ToString(value, 8).PadLeft(width - 1, '0') + "\0")
            .CopyTo(h, at);

    private static void WriteData(Stream s, byte[] data)
    {
        s.Write(data);
        s.Write(new byte[(512 - data.Length % 512) % 512]);
    }
}
