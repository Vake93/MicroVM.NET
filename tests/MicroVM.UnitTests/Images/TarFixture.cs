namespace MicroVM.UnitTests.Images;

/// <summary>Builds layer tars in memory.</summary>
internal sealed class TarFixture
{
    readonly MemoryStream _stream = new();
    readonly TarWriter _writer;
    static readonly DateTimeOffset T = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public TarFixture(TarEntryFormat format = TarEntryFormat.Pax)
    {
        Format = format;
        _writer = new TarWriter(_stream, format, leaveOpen: true);
    }

    public TarEntryFormat Format { get; }

    TarEntry New(TarEntryType type, string name) =>
        Format switch
        {
            TarEntryFormat.Pax => new PaxTarEntry(type, name),
            TarEntryFormat.Gnu => new GnuTarEntry(type, name),
            TarEntryFormat.Ustar => new UstarTarEntry(type, name),
            _ => new V7TarEntry(
                type == TarEntryType.RegularFile ? TarEntryType.V7RegularFile : type,
                name
            ),
        };

    TarFixture Add(TarEntry e, int mode, int uid, int gid)
    {
        e.Mode = (UnixFileMode)mode;
        e.Uid = uid;
        e.Gid = gid;
        e.ModificationTime = T;
        _writer.WriteEntry(e);
        return this;
    }

    public TarFixture Dir(string name, int mode = 0x1ED, int uid = 0, int gid = 0) =>
        Add(New(TarEntryType.Directory, name), mode, uid, gid);

    public TarFixture File(
        string name,
        string content,
        int mode = 0x1A4,
        int uid = 0,
        int gid = 0
    ) => File(name, Encoding.UTF8.GetBytes(content), mode, uid, gid);

    public TarFixture File(string name, byte[] content, int mode = 0x1A4, int uid = 0, int gid = 0)
    {
        TarEntry e = New(TarEntryType.RegularFile, name);
        e.DataStream = new MemoryStream(content);
        return Add(e, mode, uid, gid);
    }

    public TarFixture Symlink(string name, string target)
    {
        TarEntry e = New(TarEntryType.SymbolicLink, name);
        e.LinkName = target;
        return Add(e, 0x1FF, 0, 0);
    }

    public TarFixture HardLink(string name, string target)
    {
        TarEntry e = New(TarEntryType.HardLink, name);
        e.LinkName = target;
        return Add(e, 0x1A4, 0, 0);
    }

    public TarFixture CharDevice(string name, int major, int minor)
    {
        PosixTarEntry e = (PosixTarEntry)New(TarEntryType.CharacterDevice, name);
        e.DeviceMajor = major;
        e.DeviceMinor = minor;
        return Add(e, 0x1B6, 0, 0);
    }

    public TarFixture Fifo(string name) => Add(New(TarEntryType.Fifo, name), 0x1A4, 0, 0);

    /// <summary>A file with extended attributes, whose values may be any bytes.</summary>
    public TarFixture FileWithXattrs(
        string name,
        byte[] content,
        params (string Name, byte[] Value)[] xattrs
    )
    {
        RawTar.WriteFile(_stream, name, content, 0x1ED, xattrs);
        return this;
    }

    public TarFixture Whiteout(string name)
    {
        int slash = name.LastIndexOf('/');
        string wh = slash < 0 ? ".wh." + name : name[..(slash + 1)] + ".wh." + name[(slash + 1)..];
        return File(wh, "", 0, 0, 0);
    }

    public TarFixture Opaque(string dir) => File(dir.TrimEnd('/') + "/.wh..wh..opq", "", 0, 0, 0);

    public MemoryStream Build()
    {
        _writer.Dispose();
        _stream.Position = 0;
        return _stream;
    }

    public byte[] Bytes() => Build().ToArray();
}
