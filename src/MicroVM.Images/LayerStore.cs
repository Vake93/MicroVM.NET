using System.IO.Compression;
using ZstdSharp;

namespace MicroVM.Images;

/// <summary>Uncompressed, verified layer tars in the cache: layers/sha256/&lt;diff id&gt;.tar.</summary>
internal sealed class LayerStore
{
    readonly BlobStore _store;
    readonly string _dir;

    public LayerStore(BlobStore store)
    {
        _store = store;
        _dir = Path.Combine(store.Root, "layers", "sha256");
        Directory.CreateDirectory(_dir);
    }

    /// <summary>Paths of the uncompressed layer tars, in layer order.</summary>
    public async Task<IReadOnlyList<string>> PrepareAsync(
        ResolvedImage image,
        ImageLimits limits,
        CancellationToken ct
    )
    {
        string[] result = new string[image.Layers.Count];
        long budget = limits.MaxTotalBytes;
        for (int i = 0; i < result.Length; i++)
        {
            LayerBlob layer = image.Layers[i];
            string path = Path.Combine(_dir, layer.DiffId.Hex + ".tar");
            if (!File.Exists(path))
                await DecompressAsync(layer, path, budget, image.Description, ct)
                    .ConfigureAwait(false);
            budget -= new FileInfo(path).Length;
            if (budget < 0)
                throw new ImagePipelineException(
                    $"{image.Description} is larger than the limit of {limits.MaxTotalBytes} bytes uncompressed."
                );
            result[i] = path;
        }
        return result;
    }

    async Task DecompressAsync(
        LayerBlob layer,
        string final,
        long maxBytes,
        string what,
        CancellationToken ct
    )
    {
        string temp = _store.NewTempPath(".tar");
        try
        {
            FileStream input = new(
                layer.BlobPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                1 << 16,
                useAsync: true
            );
            await using (input.ConfigureAwait(false))
            {
                byte[] magic = new byte[4];
                int got = await input
                    .ReadAtLeastAsync(magic, 4, throwOnEndOfStream: false, ct)
                    .ConfigureAwait(false);
                input.Position = 0;
                Stream decoded = Open(input, magic.AsSpan(0, got));
                await using ConfiguredAsyncDisposable decodedScope = decoded.ConfigureAwait(false);
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                FileStream output = new(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    1 << 16,
                    useAsync: true
                );
                await using ConfiguredAsyncDisposable outputScope = output.ConfigureAwait(false);
                byte[] buf = new byte[1 << 17];
                long total = 0;
                int n;
                try
                {
                    while ((n = await decoded.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        total += n;
                        if (total > maxBytes)
                            throw new ImagePipelineException(
                                $"{what}: a layer is larger than the remaining size limit of {maxBytes} bytes uncompressed."
                            );
                        hash.AppendData(buf, 0, n);
                        await output.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (e is InvalidDataException or ZstdException)
                {
                    throw new ImagePipelineException(
                        $"{what}: layer {layer.DiffId} could not be decompressed: {e.Message}",
                        e
                    );
                }
                Digest actual = Digest.FromHash(hash.GetHashAndReset());
                if (actual != layer.DiffId)
                    throw new ImagePipelineException(
                        $"{what}: layer content digest {actual} does not match the config's diff ID {layer.DiffId}. The image is corrupt."
                    );
            }
            BlobStore.MoveIntoPlace(temp, final);
        }
        finally
        {
            BlobStore.TryDelete(temp);
        }
    }

    static Stream Open(Stream input, ReadOnlySpan<byte> magic)
    {
        if (magic.Length >= 2 && magic[0] == 0x1f && magic[1] == 0x8b)
            return new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        if (
            magic.Length >= 4
            && magic[0] == 0x28
            && magic[1] == 0xb5
            && magic[2] == 0x2f
            && magic[3] == 0xfd
        )
            return new DecompressionStream(input, leaveOpen: true);
        return new NonClosingStream(input);
    }

    /// <summary>Lets an uncompressed layer use the same disposal path without closing the input.</summary>
    sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken ct = default
        ) => inner.ReadAsync(buffer, ct);

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
