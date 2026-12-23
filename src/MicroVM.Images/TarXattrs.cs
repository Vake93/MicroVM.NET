using System.Globalization;

namespace MicroVM.Images;

/// <summary>What an image's tar headers may use of the host's memory, over all its layers.</summary>
internal sealed class HeaderBudget(ImageLimits limits)
{
    int _entries;
    long _bytes;

    public void AddEntry()
    {
        if (++_entries > limits.MaxEntries)
            throw new ImagePipelineException(
                $"The image has more than {limits.MaxEntries} tar entries."
            );
    }

    /// <summary>A PAX or long-name header, which <see cref="System.Formats.Tar"/> reads into memory whole.</summary>
    public void AddExtendedHeader(long size)
    {
        if (size > limits.MaxExtendedHeaderBytes)
            throw new ImagePipelineException(
                $"A tar extended header of {size} bytes is too large."
            );
        _bytes += size;
        if (_bytes > limits.MaxTotalExtendedHeaderBytes)
            throw new ImagePipelineException(
                $"The image's tar extended headers are larger than {limits.MaxTotalExtendedHeaderBytes} bytes in total."
            );
    }
}

/// <summary>
/// Walks a tar's headers before <see cref="System.Formats.Tar"/> reads them: checks the limits, and reads extended
/// attributes from PAX headers as raw bytes. TarReader decodes PAX values as UTF-8, which loses binary values such as
/// most file capabilities.
/// </summary>
internal static class TarXattrs
{
    public const string PaxPrefix = "SCHILY.xattr.";

    const int Block = 512;

    /// <summary>
    /// The xattrs to keep of each entry, keyed by the entry's ordinal as <see cref="System.Formats.Tar.TarReader"/>
    /// counts them: PAX and GNU long-name headers belong to the entry after them; every other header is an entry.
    /// </summary>
    public static async Task<Dictionary<int, List<Xattr>>> ReadAsync(
        Stream tar,
        HeaderBudget budget,
        CancellationToken ct
    )
    {
        Dictionary<int, List<Xattr>> result = [];
        byte[] header = new byte[Block];
        int ordinal = -1;
        // What the last PAX header says about the entry after it.
        (List<Xattr>? Xattrs, long? Size) pax = default;
        while (true)
        {
            int got = await tar.ReadAtLeastAsync(header, Block, throwOnEndOfStream: false, ct)
                .ConfigureAwait(false);
            if (IsEndOfArchive(header, got))
                return result;

            byte type = header[156];
            long size = ParseSize(header.AsSpan(124, 12));
            switch ((char)type)
            {
                case 'x':
                case 'X':
                {
                    budget.AddExtendedHeader(size);
                    byte[] data = new byte[size];
                    await tar.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                    await SkipAsync(tar, Padding(size), ct).ConfigureAwait(false);
                    pax = ParseRecords(data);
                    continue;
                }
                case 'L':
                case 'K':
                    budget.AddExtendedHeader(size);
                    await SkipAsync(tar, size + Padding(size), ct).ConfigureAwait(false);
                    continue;
                case 'g':
                    budget.AddExtendedHeader(size); // TarReader returns it as an entry
                    break;
            }

            ordinal++;
            budget.AddEntry();
            if (pax.Xattrs is { Count: > 0 })
                result[ordinal] = pax.Xattrs;
            long dataSize = pax.Size ?? size;
            pax = default;
            if (HasData(type))
                await SkipAsync(tar, checked(dataSize + Padding(dataSize)), ct)
                    .ConfigureAwait(false);
        }
    }

    /// <summary>A tar ends at a block of zeros, or with the stream, but never inside a header.</summary>
    static bool IsEndOfArchive(byte[] header, int got)
    {
        if (got is > 0 and < Block)
            throw new EndOfStreamException("It ends inside a header.");
        return got == 0 || header.All(b => b == 0);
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
            ReadOnlySpan<byte> record = TakeRecord(ref data);
            int eq = record.IndexOf((byte)'=');
            if (eq <= 0)
                throw new ImagePipelineException("A PAX header has a record without a key.");
            string key = Encoding.UTF8.GetString(record[..eq]);
            ReadOnlySpan<byte> value = record[(eq + 1)..];
            if (key.StartsWith(PaxPrefix, StringComparison.Ordinal))
            {
                string name = key[PaxPrefix.Length..];
                if (Keep(name))
                    xattrs.Add(new Xattr(name, value.ToArray()));
            }
            else if (
                key == "size"
                && long.TryParse(
                    Encoding.ASCII.GetString(value),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long s
                )
            )
                size = s;
        }
        return (xattrs, size);
    }

    /// <summary>
    /// Takes the next "length key=value\n" record off <paramref name="data"/>, without its length and newline.
    /// </summary>
    static ReadOnlySpan<byte> TakeRecord(ref ReadOnlySpan<byte> data)
    {
        int space = data.IndexOf((byte)' ');
        if (
            space is <= 0 or > 10
            || !int.TryParse(
                Encoding.ASCII.GetString(data[..space]),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int length
            )
            || length <= space + 2
            || length > data.Length
            || data[length - 1] != (byte)'\n'
        )
            throw new ImagePipelineException("A PAX header has a malformed record.");
        ReadOnlySpan<byte> record = data[(space + 1)..(length - 1)];
        data = data[length..];
        return record;
    }

    /// <summary>Octal ASCII, or GNU base-256 when the top bit of the first byte is set.</summary>
    static long ParseSize(ReadOnlySpan<byte> field)
    {
        if ((field[0] & 0x80) != 0)
        {
            long v = field[0] & 0x7F;
            foreach (byte b in field[1..])
                v = checked((v * 256) + b);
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
            if (count > s.Length - s.Position)
                throw new EndOfStreamException("It ends inside an entry.");
            s.Seek(count, SeekOrigin.Current);
            return;
        }
        byte[] buffer = new byte[Math.Min(count, 81920)];
        while (count > 0)
        {
            int n = await s.ReadAsync(buffer.AsMemory(0, (int)Math.Min(count, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("It ends inside an entry.");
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
