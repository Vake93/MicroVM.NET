namespace MicroVM.Images;

/// <summary>
/// Content-addressed files under the cache root. Writes go to a unique temp name and are renamed into
/// place, so several processes can fill the cache at once.
/// </summary>
internal sealed class BlobStore
{
    /// <summary>Tells our temporary files from others in the same folder, whose names can be GUIDs too.</summary>
    private const string TempPrefix = "microvm-";

    /// <param name="root">The cache folder.</param>
    /// <param name="createRoot">
    /// Creates it, closed to other users (IHostPlatform.CreateUserDirectory): it holds whole images, with files that only
    /// root could read in the image.
    /// </param>
    public BlobStore(string root, Action<string> createRoot)
    {
        Root = root;
        createRoot(root);
        Directory.CreateDirectory(BlobDir);
        Directory.CreateDirectory(TempDir);
    }

    /// <summary>
    /// The user's local data folder (Local AppData; XDG_DATA_HOME or ~/.local/share on Linux). Create is needed:
    /// GetFolderPath returns "" for a missing folder, which would put the cache in the current directory.
    /// </summary>
    public static string DefaultRoot
    {
        get
        {
            string data = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create
            );
            if (!Path.IsPathFullyQualified(data))
                throw new IOException(
                    "The user's local data folder could not be found or created, so there is nowhere to keep the image cache."
                );
            return Path.Combine(data, "microvm");
        }
    }

    public string Root { get; }

    public string TempDir => Path.Combine(Root, "tmp");

    private string BlobDir => Path.Combine(Root, "blobs", "sha256");

    /// <summary>Opens a file for asynchronous reading.</summary>
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);

    /// <summary>
    /// Copies into a new file, hashing with SHA-256; throws <paramref name="tooBig"/>() past the budget. A file trusted
    /// by its name needs <paramref name="flushToDisk"/>, or a power loss could leave it incomplete.
    /// </summary>
    public static async Task<(Digest Digest, long Length)> CopyHashedAsync(
        Stream source,
        string temp,
        ByteBudget budget,
        Func<Exception> tooBig,
        bool flushToDisk,
        CancellationToken ct
    )
    {
        FileStream file = new(
            temp,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1 << 16,
            useAsync: true
        );
        await using ConfiguredAsyncDisposable fileScope = file.ConfigureAwait(false);
        (Digest digest, long length) = await CopyHashedAsync(source, file, budget, tooBig, ct)
            .ConfigureAwait(false);
        if (flushToDisk)
            file.Flush(flushToDisk: true);
        return (digest, length);
    }

    /// <summary>The same into an open stream.</summary>
    public static async Task<(Digest Digest, long Length)> CopyHashedAsync(
        Stream source,
        Stream destination,
        ByteBudget budget,
        Func<Exception> tooBig,
        CancellationToken ct
    )
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        byte[] buf = new byte[1 << 17];
        int n;
        while ((n = await source.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (!budget.Take(n))
                throw tooBig();
            hash.AppendData(buf, 0, n);
            await destination.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        return (Digest.FromHash(hash.GetHashAndReset()), total);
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

    /// <summary>
    /// Deletes temporary files that a process left behind when it was killed. Only ours: the app chooses the cache
    /// folder, which may have had a tmp folder already.
    /// </summary>
    public void DeleteStaleTempFiles()
    {
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        foreach (FileInfo file in new DirectoryInfo(TempDir).EnumerateFiles(TempPrefix + "*"))
            if (file.LastWriteTimeUtc < old && IsTempName(file.Name))
                TryDelete(file.FullName);
    }

    public async Task<byte[]> ReadAsync(Digest d, long max, string what, CancellationToken ct)
    {
        long length = new FileInfo(BlobPath(d)).Length;
        if (length > max)
            throw new ImagePipelineException(
                $"The {what} is {length} bytes, over the limit of {max}."
            );
        return await File.ReadAllBytesAsync(BlobPath(d), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a small text file whole. Does nothing if it already has this text, and retries while another start has
    /// it open: Windows refuses to replace a file in use.
    /// </summary>
    public async Task WriteTextAsync(string path, string text, CancellationToken ct)
    {
        Directory.CreateDirectory(
            Path.GetDirectoryName(path)
                ?? throw new ArgumentException($"No directory in '{path}'.", nameof(path))
        );
        string temp = NewTempPath();
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (
                        File.Exists(path)
                        && await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) == text
                    )
                        return;
                    await File.WriteAllTextAsync(temp, text, ct).ConfigureAwait(false);
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception e)
                    when (e is IOException or UnauthorizedAccessException && attempt < 20)
                {
                    await Task.Delay(Random.Shared.Next(5, 30), ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public string BlobPath(Digest d) => Path.Combine(BlobDir, d.Hex);

    public bool Has(Digest d) => File.Exists(BlobPath(d));

    /// <summary>
    /// The path of a stored blob, or null. Throws if it doesn't have the size that the manifest gives: a cached blob is
    /// checked like a new one.
    /// </summary>
    public string? Find(Digest d, long expectedSize)
    {
        FileInfo blob = new(BlobPath(d));
        if (!blob.Exists)
            return null;
        CheckSize(d, blob.Length, expectedSize);
        return blob.FullName;
    }

    /// <summary>Throws if a blob doesn't have the size that the manifest gives.</summary>
    public static void CheckSize(Digest d, long actual, long expected)
    {
        if (actual != expected)
            throw new ImagePipelineException($"Blob {d} is {actual} bytes, expected {expected}.");
    }

    /// <summary>A unique path in the cache's temp directory, on the same volume as the cache.</summary>
    public string NewTempPath(string suffix = "") =>
        Path.Combine(TempDir, TempPrefix + Guid.NewGuid().ToString("N") + suffix);

    /// <summary>Stores bytes already in memory, checked against their digest like any blob.</summary>
    public async Task PutBytesAsync(byte[] bytes, Digest digest, CancellationToken ct)
    {
        using MemoryStream ms = new(bytes, writable: false);
        await PutAsync(ms, digest, bytes.Length, bytes.Length, ct).ConfigureAwait(false);
    }

    public async Task<string> PutAsync(
        Stream source,
        Digest expected,
        long expectedSize,
        long maxSize,
        CancellationToken ct
    )
    {
        if (Find(expected, expectedSize) is { } stored)
            return stored;

        string final = BlobPath(expected);
        string temp = NewTempPath();
        try
        {
            (Digest actual, long total) = await CopyHashedAsync(
                    source,
                    temp,
                    new ByteBudget(Math.Min(expectedSize, maxSize)),
                    () =>
                        new ImagePipelineException(
                            $"Blob {expected} is larger than expected ({expectedSize} bytes)."
                        ),
                    flushToDisk: true,
                    ct
                )
                .ConfigureAwait(false);
            CheckSize(expected, total, expectedSize);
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

    /// <summary>Stores a blob whose digest isn't known yet. Returns its path.</summary>
    public async Task<string> PutUnknownAsync(Stream source, long maxSize, CancellationToken ct)
    {
        string temp = NewTempPath();
        try
        {
            (Digest digest, _) = await CopyHashedAsync(
                    source,
                    temp,
                    new ByteBudget(maxSize),
                    () =>
                        new ImagePipelineException(
                            $"A blob is larger than the limit of {maxSize} bytes."
                        ),
                    flushToDisk: true,
                    ct
                )
                .ConfigureAwait(false);
            string final = BlobPath(digest);
            MoveIntoPlace(temp, final);
            return final;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Whether <see cref="NewTempPath"/> could have made this name.</summary>
    private static bool IsTempName(string name) =>
        name.StartsWith(TempPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(
            Path.GetFileNameWithoutExtension(name)[TempPrefix.Length..],
            "N",
            out _
        );
}
