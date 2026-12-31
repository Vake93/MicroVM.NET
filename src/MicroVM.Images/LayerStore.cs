using System.Collections;
using System.IO.Compression;
using ZstdSharp;

namespace MicroVM.Images;

/// <summary>Fetches and uncompresses an image's layers into verified temporary tars, several at a time.</summary>
internal sealed class LayerStore(BlobStore store)
{
    /// <summary>Layers downloaded and uncompressed at once. A few large layers dominate most images.</summary>
    private static readonly int Parallelism = Math.Clamp(Environment.ProcessorCount, 1, 4);

    /// <summary>The uncompressed layer tars, in layer order. Dispose the result to delete them.</summary>
    public async Task<LayerTars> PrepareAsync(
        ResolvedImage image,
        ImageLimits limits,
        ConversionProgress? progress,
        CancellationToken ct
    )
    {
        LayerTars tars = new([.. image.DiffIds.Select(_ => store.NewTempPath(".tar"))]);
        ByteBudget budget = new(limits.MaxTotalBytes);

        ImagePipelineException TooBig() =>
            new(
                $"{image.Description} is larger than the limit of {limits.MaxTotalBytes} bytes uncompressed."
            );

        async ValueTask PrepareLayerAsync(int i, CancellationToken layerCt)
        {
            string blob = await image.Layers.FetchAsync(i, progress, layerCt).ConfigureAwait(false);
            await DecompressAsync(
                    blob,
                    image.DiffIds[i],
                    tars[i],
                    budget,
                    TooBig,
                    image.Description,
                    progress,
                    layerCt
                )
                .ConfigureAwait(false);
        }

        try
        {
            if (progress is not null)
            {
                image.Layers.Expect(progress);
                progress.Begin();
            }
            await Parallel
                .ForEachAsync(
                    Enumerable.Range(0, tars.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Parallelism,
                        CancellationToken = ct,
                    },
                    PrepareLayerAsync
                )
                .ConfigureAwait(false);
            progress?.Unpacking.Finish();
            return tars;
        }
        catch
        {
            tars.Dispose();
            throw;
        }
    }

    private static async Task DecompressAsync(
        string blob,
        Digest diffId,
        string tar,
        ByteBudget budget,
        Func<Exception> tooBig,
        string what,
        ConversionProgress? progress,
        CancellationToken ct
    )
    {
        FileStream input = BlobStore.OpenRead(blob);
        await using ConfiguredAsyncDisposable inputScope = input.ConfigureAwait(false);
        byte[] magic = new byte[4];
        int got = await input
            .ReadAtLeastAsync(magic, 4, throwOnEndOfStream: false, ct)
            .ConfigureAwait(false);
        input.Position = 0;
        // An uncompressed layer is read from input itself; disposing it twice does nothing.
        Stream decoded = Open(progress?.Unpacking.Count(input) ?? input, magic.AsSpan(0, got));
        await using ConfiguredAsyncDisposable decodedScope = decoded.ConfigureAwait(false);
        Digest actual;
        try
        {
            (actual, _) = await BlobStore
                .CopyHashedAsync(decoded, tar, budget, tooBig, flushToDisk: false, ct)
                .ConfigureAwait(false);
        }
        catch (Exception e)
            when (e is InvalidDataException or ZstdException or EndOfStreamException)
        {
            throw new ImagePipelineException(
                $"{what}: layer {diffId} could not be decompressed: {e.Message}",
                e
            );
        }
        if (actual != diffId)
            throw new ImagePipelineException(
                $"{what}: layer content digest {actual} does not match the config's diff ID {diffId}. The image is corrupt."
            );
    }

    private static Stream Open(Stream input, ReadOnlySpan<byte> magic)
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
        return input;
    }
}

/// <summary>Uncompressed layer tars, needed only while the image is converted. Disposing deletes them.</summary>
internal sealed class LayerTars(IReadOnlyList<string> paths) : IReadOnlyList<string>, IDisposable
{
    public string this[int index] => paths[index];
    public int Count => paths.Count;

    public IEnumerator<string> GetEnumerator() => paths.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        foreach (string path in paths)
            BlobStore.TryDelete(path);
    }
}

/// <summary>A limit on bytes, shared by copies that run in parallel.</summary>
internal sealed class ByteBudget(long max)
{
    private long _used;

    /// <summary>Counts <paramref name="bytes"/>. False once the total is over the limit.</summary>
    public bool Take(long bytes) => Interlocked.Add(ref _used, bytes) <= max;
}
