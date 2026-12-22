namespace MicroVM.Images;

/// <summary>
/// Reads extended attributes from a tar's PAX headers as raw bytes. <see cref="System.Formats.Tar"/> decodes PAX
/// values as UTF-8, which loses binary values such as most file capabilities, so this walks the headers itself.
/// </summary>
internal static class TarXattrs
{
    public const string PaxPrefix = "SCHILY.xattr.";

    const int Block = 512;

    /// <summary>
    /// The xattrs of each entry, keyed by the entry's ordinal as <see cref="System.Formats.Tar.TarReader"/> counts
    /// them: PAX and GNU long-name headers belong to the entry after them; every other header is an entry.
    /// </summary>
    public static async Task<Dictionary<int, List<Xattr>>> ReadAsync(
        Stream tar,
        CancellationToken ct
    )
    {
        Dictionary<int, List<Xattr>> result = [];
        byte[] header = new byte[Block];
        int ordinal = -1;
        List<Xattr>? pending = null;
        long? paxSize = null;
        while (true)
        {
            int got = await tar.ReadAtLeastAsync(header, Block, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            if (got < Block || header.All(b => b == 0))
                return result;

            byte type = header[156];
            long size = ParseSize(header.AsSpan(124, 12));
            switch ((char)type)
            {
                case 'x':
                case 'X':
                {
                    if (size > 16 << 20)
                        throw new ImagePipelineException(
                            $"A PAX header of {size} bytes is too large."
                        );
                    byte[] data = new byte[size];
                    await tar.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                    await SkipAsync(tar, Padding(size), ct).ConfigureAwait(false);
                    (pending, paxSize) = ParseRecords(data);
                    continue;
                }
                case 'L':
                case 'K':
                    await SkipAsync(tar, size + Padding(size), ct).ConfigureAwait(false);
                    continue;
            }

            ordinal++;
            if (pending is { Count: > 0 })
                result[ordinal] = pending;
            long dataSize = paxSize ?? size;
            pending = null;
            paxSize = null;
            if (HasData(type))
                await SkipAsync(tar, dataSize + Padding(dataSize), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Hard links, symlinks, devices, directories and FIFOs carry no data, whatever their size field says.</summary>
    static bool HasData(byte type) =>
        type is not ((byte)'1' or (byte)'2' or (byte)'3' or (byte)'4' or (byte)'5' or (byte)'6');

    static long Padding(long size) => (Block - size % Block) % Block;

    static (List<Xattr> Xattrs, long? Size) ParseRecords(ReadOnlySpan<byte> data)
    {
        List<Xattr> xattrs = [];
        long? size = null;
        while (data.Length > 0)
        {
            int space = data.IndexOf((byte)' ');
            if (
                space <= 0
                || !int.TryParse(
                    Encoding.ASCII.GetString(data[..space]),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out int length
                )
                || length <= space + 2
                || length > data.Length
                || data[length - 1] != (byte)'\n'
            )
                throw new ImagePipelineException("A PAX header has a malformed record.");
            ReadOnlySpan<byte> record = data[(space + 1)..(length - 1)];
            int eq = record.IndexOf((byte)'=');
            if (eq <= 0)
                throw new ImagePipelineException("A PAX header has a record without a key.");
            string key = Encoding.UTF8.GetString(record[..eq]);
            ReadOnlySpan<byte> value = record[(eq + 1)..];
            if (
                key.StartsWith(PaxPrefix, StringComparison.Ordinal)
                && key.Length > PaxPrefix.Length
            )
                xattrs.Add(new Xattr(key[PaxPrefix.Length..], value.ToArray()));
            else if (
                key == "size"
                && long.TryParse(
                    Encoding.ASCII.GetString(value),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out long s
                )
            )
                size = s;
            data = data[length..];
        }
        return (xattrs, size);
    }

    /// <summary>Octal ASCII, or GNU base-256 when the top bit of the first byte is set.</summary>
    static long ParseSize(ReadOnlySpan<byte> field)
    {
        if ((field[0] & 0x80) != 0)
        {
            long v = field[0] & 0x7F;
            foreach (byte b in field[1..])
                v = checked((v << 8) | b);
            return v;
        }
        long n = 0;
        foreach (byte b in field)
        {
            if (b is 0 or (byte)' ')
            {
                if (n > 0)
                    break;
                continue;
            }
            if (b is < (byte)'0' or > (byte)'7')
                throw new ImagePipelineException("A tar header has an invalid size field.");
            n = checked(n * 8 + (b - '0'));
        }
        return n;
    }

    static async Task SkipAsync(Stream s, long count, CancellationToken ct)
    {
        if (count == 0)
            return;
        if (s.CanSeek)
        {
            s.Seek(count, SeekOrigin.Current);
            return;
        }
        byte[] buffer = new byte[Math.Min(count, 81920)];
        while (count > 0)
        {
            int n = await s.ReadAsync(buffer.AsMemory(0, (int)Math.Min(count, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException();
            count -= n;
        }
    }

    /// <summary>
    /// Names a Linux guest can use from a flattened image. trusted.overlay.* is dropped: overlayfs would read it
    /// from the read-only lower layer as its own metadata (SPEC section 7 flattens layers on the host instead).
    /// </summary>
    public static bool Keep(string name) =>
        name.StartsWith("user.", StringComparison.Ordinal)
        || name.StartsWith("security.", StringComparison.Ordinal)
        || (
            name.StartsWith("trusted.", StringComparison.Ordinal)
            && !name.StartsWith("trusted.overlay.", StringComparison.Ordinal)
        )
        || name is "system.posix_acl_access" or "system.posix_acl_default";
}
