namespace MicroVM.Images;

/// <summary>
/// Content-addressed files under the cache root. Writes go to a unique temp name and are renamed into
/// place, so several processes can fill the cache at once.
/// </summary>
internal sealed class BlobStore
{
    public string Root { get; }

    public BlobStore(string root)
    {
        Root = root;
        Directory.CreateDirectory(BlobDir);
        Directory.CreateDirectory(TempDir);
    }

    public static string DefaultRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm"
        );

    string BlobDir => Path.Combine(Root, "blobs", "sha256");
    public string TempDir => Path.Combine(Root, "tmp");

    public string BlobPath(Digest d) => Path.Combine(BlobDir, d.Hex);

    public bool Has(Digest d) => File.Exists(BlobPath(d));

    /// <summary>A unique path in the cache's temp directory, on the same volume as the cache.</summary>
    public string NewTempPath(string suffix = "") =>
        Path.Combine(TempDir, Guid.NewGuid().ToString("N") + suffix);

    /// <summary>Copy a stream into the store, checking its digest and, when known, its size.</summary>
    public async Task<string> PutAsync(
        Stream source,
        Digest expected,
        long? expectedSize,
        long maxSize,
        CancellationToken ct
    )
    {
        string final = BlobPath(expected);
        if (File.Exists(final))
            return final;

        string temp = NewTempPath();
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (
                FileStream file = new(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    1 << 16,
                    useAsync: true
                )
            )
            {
                byte[] buf = new byte[1 << 16];
                int n;
                while ((n = await source.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > maxSize || (expectedSize is { } s && total > s))
                        throw new ImagePipelineException(
                            $"Blob {expected} is larger than expected ({(expectedSize?.ToString() ?? $"limit {maxSize}")} bytes)."
                        );
                    hash.AppendData(buf, 0, n);
                    await file.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
            }
            if (expectedSize is { } size && total != size)
                throw new ImagePipelineException(
                    $"Blob {expected} is {total} bytes, expected {size}."
                );
            Digest actual = Digest.FromHash(hash.GetHashAndReset());
            if (actual != expected)
                throw new ImagePipelineException(
                    $"Blob digest mismatch: expected {expected}, got {actual}. The download or archive is corrupt."
                );
            MoveIntoPlace(temp, final);
            return final;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Copy a stream into the store when its digest isn't known in advance. Returns the digest.</summary>
    public async Task<(Digest Digest, string Path)> PutUnknownAsync(
        Stream source,
        long maxSize,
        CancellationToken ct
    )
    {
        string temp = NewTempPath();
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (
                FileStream file = new(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    1 << 16,
                    useAsync: true
                )
            )
            {
                byte[] buf = new byte[1 << 16];
                int n;
                while ((n = await source.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > maxSize)
                        throw new ImagePipelineException(
                            $"A blob is larger than the limit of {maxSize} bytes."
                        );
                    hash.AppendData(buf, 0, n);
                    await file.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
            }
            Digest digest = Digest.FromHash(hash.GetHashAndReset());
            string final = BlobPath(digest);
            MoveIntoPlace(temp, final);
            return (digest, final);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Rename a finished temp file to its final name. If another process got there first, keep theirs.</summary>
    public static void MoveIntoPlace(string temp, string final)
    {
        try
        {
            File.Move(temp, final, overwrite: false);
        }
        catch (IOException) when (File.Exists(final))
        {
            // Same content, written by someone else.
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
