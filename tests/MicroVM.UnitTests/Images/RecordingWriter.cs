namespace MicroVM.UnitTests.Images;

/// <summary>Captures what a flattener writes, for assertions.</summary>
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
        List<Stream> streams = [.. layers.Select(l => (Stream)l.Build())];
        Flattener flat = await Flattener.BuildAsync(
            streams,
            new ImageLimits(),
            TestContext.Current.CancellationToken
        );
        RecordingWriter w = new();
        await flat.WriteAsync(
            w,
            i =>
            {
                streams[i].Position = 0;
                return new NonDisposingStream(streams[i]);
            },
            TestContext.Current.CancellationToken
        );
        return w;
    }

    /// <summary>Pass 2 disposes each layer stream; tests reuse the in-memory streams.</summary>
    sealed class NonDisposingStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void Flush() { }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        protected override void Dispose(
            bool disposing
        ) { /* the test owns the inner stream */
        }
    }
}
