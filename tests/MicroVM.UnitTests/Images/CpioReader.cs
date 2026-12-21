using System.Globalization;
using System.Text;

namespace MicroVM.UnitTests.Images;

/// <summary>Parses newc archives, including several concatenated ones, the way the kernel does.</summary>
internal static class CpioReader
{
    public sealed record Entry(
        string Name,
        uint Ino,
        uint Mode,
        uint Uid,
        uint Gid,
        uint Nlink,
        uint MTime,
        byte[] Data,
        uint RdevMajor,
        uint RdevMinor
    )
    {
        public uint Type => Mode & 0xF000;
        public uint Perm => Mode & 0xFFF;
        public string Text => Encoding.UTF8.GetString(Data);
    }

    public static List<Entry> Read(byte[] data)
    {
        var result = new List<Entry>();
        var pos = 0;
        while (pos < data.Length)
        {
            if (data[pos] == 0)
            {
                pos++;
                continue;
            } // padding between archives
            var magic = Encoding.ASCII.GetString(data, pos, 6);
            if (magic != "070701")
                throw new InvalidDataException($"bad magic at {pos}: {magic}");
            uint F(int i) =>
                uint.Parse(
                    Encoding.ASCII.GetString(data, pos + 6 + i * 8, 8),
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture
                );
            var ino = F(0);
            var mode = F(1);
            var uid = F(2);
            var gid = F(3);
            var nlink = F(4);
            var mtime = F(5);
            var size = F(6);
            var rmaj = F(9);
            var rmin = F(10);
            var namesize = F(11);
            var nameStart = pos + 110;
            var name = Encoding.UTF8.GetString(data, nameStart, (int)namesize - 1);
            var dataStart = Align(nameStart + (int)namesize);
            var body = data.AsSpan(dataStart, (int)size).ToArray();
            pos = Align(dataStart + (int)size);
            if (name == "TRAILER!!!")
                continue;
            result.Add(new Entry(name, ino, mode, uid, gid, nlink, mtime, body, rmaj, rmin));
        }
        return result;
    }

    static int Align(int p) => (p + 3) & ~3;
}
