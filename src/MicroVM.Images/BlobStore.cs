using System.Runtime.Versioning;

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
        if (!OperatingSystem.IsWindows())
            CreatePrivate(root);
        Directory.CreateDirectory(BlobDir);
        Directory.CreateDirectory(TempDir);
    }

    /// <summary>
    /// Closes the cache to other users: it holds whole images, with files that only root could read in the image.
    /// Windows profiles are private already.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static void CreatePrivate(string root)
    {
        const UnixFileMode OwnerOnly =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(root, OwnerOnly);
        if ((File.GetUnixFileMode(root) & ~OwnerOnly) == 0)
            return;
        try
        {
            File.SetUnixFileMode(root, OwnerOnly); // made by an older version, or by another program
        }
        catch (UnauthorizedAccessException) { } // someone else's folder, shared on purpose
    }

    /// <summary>Deletes temporary files that a process left behind when it was killed.</summary>
    public void DeleteStaleTempFiles()
    {
        DateTime old = DateTime.UtcNow - TimeSpan.FromDays(2);
        foreach (FileInfo file in new DirectoryInfo(TempDir).EnumerateFiles())
            if (file.LastWriteTimeUtc < old)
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

    private string BlobDir => Path.Combine(Root, "blobs", "sha256");
    public string TempDir => Path.Combine(Root, "tmp");

    public string BlobPath(Digest d) => Path.Combine(BlobDir, d.Hex);

    public bool Has(Digest d) => File.Exists(BlobPath(d));

    /// <summary>A unique path in the cache's temp directory, on the same volume as the cache.</summary>
    public string NewTempPath(string suffix = "") =>
        Path.Combine(TempDir, Guid.NewGuid().ToString("N") + suffix);

    /// <summary>Opens a file for asynchronous reading.</summary>
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);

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
        string final = BlobPath(expected);
        if (File.Exists(final))
            return final;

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
            if (total != expectedSize)
                throw new ImagePipelineException(
                    $"Blob {expected} is {total} bytes, expected {expectedSize}."
                );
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
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        FileStream file = new(
            temp,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            1 << 16,
            useAsync: true
        );
        await using (file.ConfigureAwait(false))
        {
            byte[] buf = new byte[1 << 17];
            int n;
            while ((n = await source.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (!budget.Take(n))
                    throw tooBig();
                hash.AppendData(buf, 0, n);
                await file.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            if (flushToDisk)
                file.Flush(flushToDisk: true);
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
}
