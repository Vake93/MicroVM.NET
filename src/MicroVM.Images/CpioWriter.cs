namespace MicroVM.Images;

/// <summary>
/// Writes a cpio "newc" archive, the format the kernel unpacks as an initramfs. File sizes and mtimes are 32-bit.
/// See https://docs.kernel.org/driver-api/early-userspace/buffer-format.html
/// </summary>
internal sealed class CpioWriter(Stream output)
{
    public const uint TypeDir = 0x4000,
        TypeFile = 0x8000,
        TypeSymlink = 0xA000,
        TypeChar = 0x2000,
        TypeBlock = 0x6000,
        TypeFifo = 0x1000;

    private readonly byte[] _header = new byte[110];
    private byte[]? _copyBuffer;
    private long _position;
    private uint _nextIno = 1;

    public static uint Time(DateTimeOffset t)
    {
        long s = t.ToUnixTimeSeconds();
        return s <= 0 ? 0
            : s >= uint.MaxValue ? uint.MaxValue
            : (uint)s;
    }

    public uint NewIno() => _nextIno++;

    public void WriteHeader(
        string name,
        uint mode,
        uint uid,
        uint gid,
        uint nlink,
        uint mtime,
        long size,
        uint ino,
        uint rdevMajor = 0,
        uint rdevMinor = 0
    )
    {
        if (size > uint.MaxValue)
            throw new ImagePipelineException(
                $"'{name}' is {size} bytes; the initramfs format can't hold files over 4 GiB."
            );
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        if (Array.IndexOf(nameBytes, (byte)0) >= 0)
            throw new ImagePipelineException($"Path '{name}' contains a NUL byte.");

        Span<byte> h = _header.AsSpan();
        "070701"u8.CopyTo(h);
        Hex(h[6..], ino);
        Hex(h[14..], mode);
        Hex(h[22..], uid);
        Hex(h[30..], gid);
        Hex(h[38..], nlink);
        Hex(h[46..], mtime);
        Hex(h[54..], (uint)size);
        Hex(h[62..], 0); // devmajor
        Hex(h[70..], 0); // devminor
        Hex(h[78..], rdevMajor);
        Hex(h[86..], rdevMinor);
        Hex(h[94..], (uint)nameBytes.Length + 1);
        Hex(h[102..], 0); // check
        Write(_header);
        Write(nameBytes);
        Write([0]);
        Pad();
    }

    public async Task WriteDataAsync(Stream content, long size, CancellationToken ct)
    {
        byte[] buf = _copyBuffer ??= new byte[1 << 16]; // one for every file, made on first use
        long left = size;
        while (left > 0)
        {
            int n = await content
                .ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), ct)
                .ConfigureAwait(false);
            if (n == 0)
                throw new ImagePipelineException("A file ended before its recorded size.");
            await output.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            _position += n;
            left -= n;
        }
        Pad();
    }

    public void WriteData(ReadOnlySpan<byte> data)
    {
        Write(data);
        Pad();
    }

    /// <summary>End the archive and pad it to 512 bytes, so another archive can follow.</summary>
    public void WriteTrailer()
    {
        WriteHeader("TRAILER!!!", 0, 0, 0, 1, 0, 0, 0);
        int pad = (int)((512 - _position % 512) % 512);
        Write(new byte[pad]);
    }

    private static void Hex(Span<byte> dest, uint value)
    {
        for (int i = 7; i >= 0; i--)
        {
            int d = (int)(value & 0xF);
            dest[i] = (byte)(d < 10 ? '0' + d : 'A' + d - 10);
            value >>= 4;
        }
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        output.Write(data);
        _position += data.Length;
    }

    private void Pad()
    {
        int pad = (int)((4 - _position % 4) % 4);
        if (pad > 0)
            Write(stackalloc byte[pad]);
    }
}
