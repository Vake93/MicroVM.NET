using System.Collections;
using System.IO.Compression;
using ZstdSharp;

namespace MicroVM.Images;

/// <summary>Fetches, uncompresses and checks an image's layers, several at a time.</summary>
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
            bool compressed = await DecompressAsync(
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
            if (!compressed)
                tars.UseBlob(i, blob);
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

    /// <summary>
    /// Uncompresses a layer into <paramref name="tar"/> and checks it. Only checks it, and returns false, when it isn't
    /// compressed: then the blob is the tar.
    /// </summary>
    private static async Task<bool> DecompressAsync(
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
        Stream counted = progress?.Unpacking.Count(input) ?? input;
        Stream? decoder = OpenDecoder(counted, magic.AsSpan(0, got));
        Digest actual;
        try
        {
            if (decoder is null)
            {
                (actual, _) = await BlobStore
                    .CopyHashedAsync(counted, Stream.Null, budget, tooBig, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await using ConfiguredAsyncDisposable decoderScope = decoder.ConfigureAwait(false);
                (actual, _) = await BlobStore
                    .CopyHashedAsync(decoder, tar, budget, tooBig, flushToDisk: false, ct)
                    .ConfigureAwait(false);
            }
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
        return decoder is not null;
    }

    /// <summary>null for a layer that isn't compressed.</summary>
    private static Stream? OpenDecoder(Stream input, ReadOnlySpan<byte> magic)
    {
        if (magic.Length >= 2 && magic[0] == 0x1f && magic[1] == 0x8b)
            return new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        return IsZstd(magic) ? new DecompressionStream(input, leaveOpen: true) : null;
    }

    /// <summary>
    /// A data frame, or a skippable one (0x184D2A50 to 0x184D2A5F), which some compressors, such as pzstd, begin with.
    /// </summary>
    private static bool IsZstd(ReadOnlySpan<byte> magic) =>
        magic is [0x28, 0xb5, 0x2f, 0xfd, ..] or [>= 0x50 and <= 0x5f, 0x2a, 0x4d, 0x18, ..];
}

/// <summary>
/// Uncompressed layer tars, needed only while the image is converted. Disposing deletes the temporary ones, but never a
/// blob of the cache.
/// </summary>
/// <param name="temporary">A path for each layer, whether or not a file gets there.</param>
internal sealed class LayerTars(IReadOnlyList<string> temporary)
    : IReadOnlyList<string>,
        IDisposable
{
    private readonly List<string> _paths = [.. temporary];

    public int Count => _paths.Count;
    public string this[int index] => _paths[index];

    /// <summary>For a layer that isn't compressed: its blob is read in place, rather than a copy.</summary>
    public void UseBlob(int index, string blob) => _paths[index] = blob;

    public IEnumerator<string> GetEnumerator() => _paths.GetEnumerator();

    public void Dispose()
    {
        foreach (string path in temporary)
            BlobStore.TryDelete(path);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A limit on bytes, shared by copies that run in parallel.</summary>
internal sealed class ByteBudget(long max)
{
    private long _used;

    /// <summary>Counts <paramref name="bytes"/>. False once the total is over the limit.</summary>
    public bool Take(long bytes) => Interlocked.Add(ref _used, bytes) <= max;
}
