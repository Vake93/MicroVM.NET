namespace MicroVM.Images;

/// <summary>How far an image is: downloading its layers, or else making its disk.</summary>
/// <param name="Percent">Of the download, or of making the disk.</param>
internal readonly record struct ImageProgress(
    bool IsDownload,
    int Percent,
    long DownloadedBytes,
    long DownloadBytes
);

/// <summary>
/// Adds up the work on one image, whose layers are fetched and unpacked in parallel. Reports each whole percent once,
/// one report at a time. It counts as a download until every layer is in.
/// </summary>
internal sealed class ConversionProgress
{
    private readonly Lock _gate = new();
    private readonly Action<ImageProgress> _report;
    private readonly Dictionary<Digest, (long Got, long Size)> _downloads = [];
    private readonly HashSet<Digest> _missing = [];
    private long _downloaded;
    private long _toDownload;
    private ImageProgress? _last;
    private bool _finished;

    public ConversionProgress(Action<ImageProgress> report)
    {
        _report = report;
        Copying = new Part(this);
        Unpacking = new Part(this);
        Writing = new Part(this);
    }

    /// <summary>Layers from an archive into the blob store. Unused for a registry's.</summary>
    public Part Copying { get; }

    /// <summary>Counted in bytes as stored, so before they are unpacked.</summary>
    public Part Unpacking { get; }

    /// <summary>File contents to the disk image.</summary>
    public Part Writing { get; }

    /// <summary>Call it for every layer to download before <see cref="Begin"/>. A repeated layer counts once.</summary>
    public void ExpectDownload(Digest digest, long size)
    {
        lock (_gate)
        {
            if (!_missing.Add(digest))
                return;
            _downloads[digest] = (0, size);
            _toDownload += size;
        }
    }

    public void Begin()
    {
        lock (_gate)
            ReportIfNew();
    }

    /// <summary>
    /// <paramref name="soFar"/> counts from the start of one try. A new try after a failure adds nothing until it is past
    /// the last one.
    /// </summary>
    public void Downloaded(Digest digest, long soFar)
    {
        lock (_gate)
        {
            if (!_downloads.TryGetValue(digest, out (long Got, long Size) d))
                return;
            long got = Math.Clamp(soFar, d.Got, d.Size);
            _downloads[digest] = (got, d.Size);
            _downloaded += got - d.Got;
            ReportIfNew();
        }
    }

    /// <summary>Also for a layer that another conversion downloaded meanwhile.</summary>
    public void DownloadFinished(Digest digest)
    {
        lock (_gate)
        {
            if (!_missing.Remove(digest))
                return;
            (long got, long size) = _downloads[digest];
            _downloads[digest] = (size, size);
            _downloaded += size - got;
            ReportIfNew();
        }
    }

    /// <summary>The disk is complete. Until then the most is 99%: its last bytes can take long to reach the disk.</summary>
    public void Finish()
    {
        lock (_gate)
        {
            _finished = true;
            ReportIfNew();
        }
    }

    /// <summary>Call under the gate.</summary>
    private void ReportIfNew()
    {
        ImageProgress now = Current();
        if (_last is { } last && (last.IsDownload, last.Percent) == (now.IsDownload, now.Percent))
            return;
        _last = now;
        _report(now);
    }

    private ImageProgress Current()
    {
        if (_missing.Count > 0)
            return new(
                true,
                _toDownload == 0 ? 0 : (int)(100.0 * _downloaded / _toDownload),
                _downloaded,
                _toDownload
            );
        Part[] parts = Copying.IsUsed ? [Copying, Unpacking, Writing] : [Unpacking, Writing];
        int percent = (int)(100 * parts.Average(p => p.Fraction));
        return new(false, _finished ? 100 : Math.Min(percent, 99), _downloaded, _toDownload);
    }

    /// <summary>A share of making the disk. All shares count the same, although they take different times.</summary>
    internal sealed class Part(ConversionProgress owner)
    {
        private long _total;
        private long _done;
        private long _nextLook;
        private bool _finished;

        public bool IsUsed => _total > 0;

        public double Fraction =>
            _finished ? 1
            : _total == 0 ? 0
            : Math.Min(1, (double)Interlocked.Read(ref _done) / _total);

        public void Expect(long bytes)
        {
            lock (owner._gate)
                _total = bytes;
        }

        /// <summary>
        /// Called for every read of a few KB, so it looks for a new percent only every 0.5% of this part.
        /// </summary>
        public void Add(int bytes)
        {
            long done = Interlocked.Add(ref _done, bytes);
            if (bytes == 0 || done < Volatile.Read(ref _nextLook))
                return;
            lock (owner._gate)
            {
                _nextLook = done + _total / 200;
                owner.ReportIfNew();
            }
        }

        /// <summary>Whatever was skipped, such as a layer that is already in the blob store.</summary>
        public void Finish()
        {
            lock (owner._gate)
            {
                _finished = true;
                owner.ReportIfNew();
            }
        }

        /// <summary><paramref name="stream"/>, counting what is read from it.</summary>
        public Stream Count(Stream stream) => new CountingStream(stream, Add);
    }
}
