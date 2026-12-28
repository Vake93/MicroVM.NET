using System.Buffers.Binary;

namespace MicroVM.Agent;

/// <summary>
/// Finds what a program file needs to run: a script's interpreter, or an ELF program's dynamic loader. If that is
/// missing, execve says that the program itself doesn't exist. Pure code, so it is unit-tested on any OS.
/// </summary>
internal static class ProgramFile
{
    /// <summary>Compilers put the loader's name well within this, and the kernel reads less of a #! line.</summary>
    public const int HeadSize = 4096;

    /// <summary>null if the file names none, or isn't one of the two.</summary>
    public static string? FindInterpreter(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith("#!"u8))
        {
            int end = head.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = (end < 0 ? head : head[..end])[2..].Trim(" \t"u8);
            int space = line.IndexOfAny((byte)' ', (byte)'\t');
            return Text(space < 0 ? line : line[..space]);
        }
        return head.StartsWith("\x7f"u8) && head[1..].StartsWith("ELF"u8) ? FindLoader(head) : null;
    }

    /// <summary>The PT_INTERP segment of a 64-bit little-endian program: all our guests run only those.</summary>
    private static string? FindLoader(ReadOnlySpan<byte> elf)
    {
        const int HeaderSize = 64,
            SegmentSize = 56;
        const uint PT_INTERP = 3;
        if (elf.Length < HeaderSize || elf[4] != 2 || elf[5] != 1)
            return null;
        ulong table = BinaryPrimitives.ReadUInt64LittleEndian(elf[32..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(elf[56..]);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> segment = Slice(elf, table + (ulong)(i * SegmentSize), SegmentSize);
            if (segment.IsEmpty)
                return null;
            if (BinaryPrimitives.ReadUInt32LittleEndian(segment) != PT_INTERP)
                continue;
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(segment[8..]);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(segment[32..]);
            return Text(Slice(elf, offset, size).TrimEnd((byte)0));
        }
        return null;
    }

    /// <summary>Empty if it isn't all there.</summary>
    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, ulong offset, ulong size) =>
        offset <= (ulong)data.Length && size <= (ulong)data.Length - offset
            ? data.Slice((int)offset, (int)size)
            : default;

    private static string? Text(ReadOnlySpan<byte> bytes) =>
        bytes.IsEmpty ? null : Encoding.UTF8.GetString(bytes);
}
