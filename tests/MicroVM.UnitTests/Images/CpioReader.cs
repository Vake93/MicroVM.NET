using System.Globalization;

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
        List<Entry> result = [];
        int pos = 0;
        while (pos < data.Length)
        {
            if (data[pos] == 0)
            {
                pos++;
                continue;
            } // padding between archives
            string magic = Encoding.ASCII.GetString(data, pos, 6);
            if (magic != "070701")
                throw new InvalidDataException($"bad magic at {pos}: {magic}");
            uint F(int i) =>
                uint.Parse(
                    Encoding.ASCII.GetString(data, pos + 6 + i * 8, 8),
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture
                );
            uint ino = F(0);
            uint mode = F(1);
            uint uid = F(2);
            uint gid = F(3);
            uint nlink = F(4);
            uint mtime = F(5);
            uint size = F(6);
            uint rmaj = F(9);
            uint rmin = F(10);
            uint namesize = F(11);
            int nameStart = pos + 110;
            string name = Encoding.UTF8.GetString(data, nameStart, (int)namesize - 1);
            int dataStart = Align(nameStart + (int)namesize);
            byte[] body = data.AsSpan(dataStart, (int)size).ToArray();
            pos = Align(dataStart + (int)size);
            if (name == "TRAILER!!!")
                continue;
            result.Add(new Entry(name, ino, mode, uid, gid, nlink, mtime, body, rmaj, rmin));
        }
        return result;
    }

    private static int Align(int p) => (p + 3) & ~3;
}
