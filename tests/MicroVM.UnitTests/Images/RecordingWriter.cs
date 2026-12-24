namespace MicroVM.UnitTests.Images;

internal sealed class RecordingWriter : IRootfsWriter
{
    public sealed record Entry(
        string Op,
        string Path,
        Inode Meta,
        string? Content = null,
        string? LinkTo = null
    );

    public List<Entry> Items { get; } = [];

    public Entry this[string path] => Items.Single(i => i.Path == path);

    public bool Has(string path) => Items.Any(i => i.Path == path);

    public void AddRoot(Inode meta) => Items.Add(new("root", "", meta));

    public void AddDirectory(string path, Inode meta) => Items.Add(new("dir", path, meta));

    public void AddSymlink(string path, Inode meta) =>
        Items.Add(new("symlink", path, meta, LinkTo: meta.LinkTarget));

    public void AddSpecial(string path, Inode meta) => Items.Add(new("special", path, meta));

    public async Task AddFileAsync(string path, Inode meta, Stream content, CancellationToken ct)
    {
        using MemoryStream ms = new();
        await content.CopyToAsync(ms, ct);
        Items.Add(new("file", path, meta, Encoding.UTF8.GetString(ms.ToArray())));
    }

    public void AddHardLink(string path, string existingPath, Inode meta) =>
        Items.Add(new("hardlink", path, meta, LinkTo: existingPath));

    public static async Task<RecordingWriter> FlattenAsync(params TarFixture[] layers)
    {
        List<byte[]> tars = [.. layers.Select(l => l.Bytes())];
        Flattener flat = await Flattener.BuildAsync(
            [.. tars.Select(t => (Stream)new MemoryStream(t))],
            new ImageLimits(),
            TestContext.Current.CancellationToken
        );
        RecordingWriter w = new();
        await flat.WriteAsync(
            w,
            i => new MemoryStream(tars[i]),
            TestContext.Current.CancellationToken
        );
        return w;
    }
}
