using System.Text;

namespace M0.Spike;

/// <summary>Minimal cpio newc writer, enough to append files to an initrd. Throwaway.</summary>
static class Cpio
{
    public record Entry(string Path, uint Mode, byte[] Data);

    public static void Write(Stream output, IEnumerable<Entry> entries)
    {
        uint ino = 1000;
        foreach (var e in entries)
            WriteOne(output, e.Path, e.Mode, e.Data, ino++);
        WriteOne(output, "TRAILER!!!", 0, [], 0);
        // Pad the archive to 512 bytes, as cpio tools do.
        var pad = (int)((512 - output.Position % 512) % 512);
        output.Write(new byte[pad]);
    }

    static void WriteOne(Stream s, string path, uint mode, byte[] data, uint ino)
    {
        var name = Encoding.UTF8.GetBytes(path + "\0");
        var header =
            $"070701{ino:X8}{mode:X8}{0:X8}{0:X8}{1:X8}{0:X8}{data.Length:X8}{0:X8}{0:X8}{0:X8}{0:X8}{name.Length:X8}{0:X8}";
        s.Write(Encoding.ASCII.GetBytes(header));
        s.Write(name);
        Pad4(s);
        s.Write(data);
        Pad4(s);
    }

    static void Pad4(Stream s)
    {
        while (s.Position % 4 != 0)
            s.WriteByte(0);
    }

    public const uint Dir = 0x4000 | 0x1ED; // 040755
    public const uint Exe = 0x8000 | 0x1ED; // 100755
    public const uint File = 0x8000 | 0x1A4; // 100644

    /// <summary>Base initrd followed by an uncompressed archive of extra entries.</summary>
    public static void BuildInitrd(string baseInitrd, string output, IEnumerable<Entry> extra)
    {
        using var o = System.IO.File.Create(output);
        using (var b = System.IO.File.OpenRead(baseInitrd))
            b.CopyTo(o);
        while (o.Position % 4 != 0)
            o.WriteByte(0);
        Write(o, extra);
    }
}
