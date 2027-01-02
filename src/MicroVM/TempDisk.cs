using System.ComponentModel;

namespace MicroVM;

/// <summary>
/// A disk for the files a guest writes, in a file on this machine. Pass it as <see cref="LinuxVmOptions.TempDisk"/>.
/// One VM can use it at a time; the next one finds the files the last one left. The file is deleted when the disk is
/// disposed, and also if the app crashes.
/// </summary>
/// <remarks>
/// The file grows as the guest writes, and doesn't shrink when it deletes files. Use a new disk after a crash, a failed
/// start or a guest that didn't power off in time, because the file system may be damaged. With another image, files that
/// the first VM changed hide the new image's.
/// </remarks>
public sealed class TempDisk : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly HostTempFile _file;
    private bool _attached;
    private bool _disposed;

    private TempDisk(HostTempFile file, long sizeBytes)
    {
        _file = file;
        SizeBytes = sizeBytes;
    }

    /// <summary>The most the disk can hold, a little of which the file system needs itself.</summary>
    public long SizeBytes { get; }

    /// <summary>Creates an empty disk, ready for a VM.</summary>
    /// <param name="sizeBytes">
    /// From 64 MiB to 8 TiB. Only what the guest writes takes up space, so the drive may have less free than this. But
    /// make sure it doesn't fill up: files in the guest can then be damaged without an error in the program that wrote
    /// them.
    /// </param>
    /// <param name="directory">
    /// An existing folder for the file, which gets a name of its own. null = in the user's local data folder. exFAT and
    /// FAT drives don't work.
    /// </param>
    /// <param name="cancellationToken">Cancels the creation, which leaves no file behind.</param>
    public static async Task<TempDisk> CreateAsync(
        long sizeBytes,
        string? directory = null,
        CancellationToken cancellationToken = default
    )
    {
        if (sizeBytes is < Ext4Formatter.MinSize or > Ext4Formatter.MaxSize)
            throw new ArgumentOutOfRangeException(
                nameof(sizeBytes),
                sizeBytes,
                "A temporary disk has from 64 MiB to 8 TiB."
            );
        // .NET creates files synchronously: not on the caller's thread.
        return await Task.Run(
                () =>
                    CreateFileAsync(
                        sizeBytes,
                        directory,
                        Ext4Formatter.Build(
                            sizeBytes,
                            Guid.NewGuid().ToByteArray(),
                            DateTimeOffset.UtcNow
                        ),
                        cancellationToken
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Deletes the disk. If a VM is still using it, that happens when the VM has stopped.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            if (_attached)
                return ValueTask.CompletedTask;
        }
        return DeleteAsync();
    }

    /// <summary>Claims the disk for one VM, until the result is disposed.</summary>
    internal Attachment Attach()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_attached)
                throw new InvalidOperationException(
                    "The temporary disk is in use by another VM. Stop that VM first, or create a disk for each."
                );
            _attached = true;
        }
        return new Attachment(this);
    }

    /// <summary>A disk with this written to it.</summary>
    internal static async Task<TempDisk> CreateFileAsync(
        long sizeBytes,
        string? directory,
        IEnumerable<(long Offset, byte[] Data)> content,
        CancellationToken ct
    )
    {
        if (directory is not null)
            try
            {
                directory = HostPlatformCommon.GetFullPath(directory);
                HostPlatformCommon.RequireDirectory(directory);
            }
            catch (ArgumentException e)
            {
                throw new ArgumentException(e.Message, nameof(directory), e);
            }
        try
        {
            IHostPlatform host = HostPlatforms.Current;
            if (directory is null)
            {
                string root = BlobStore.DefaultRoot;
                host.CreateUserDirectory(root); // the disk may come before the first image
                directory = Directory.CreateDirectory(Path.Combine(root, "disks")).FullName;
            }
            HostTempFile file = host.CreateTempFile(directory, sizeBytes);
            try
            {
                foreach ((long offset, byte[] data) in content)
                    await RandomAccess
                        .WriteAsync(file.Stream.SafeFileHandle, data, offset, ct)
                        .ConfigureAwait(false);
            }
            catch
            {
                await file.Stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new TempDisk(file, sizeBytes);
        }
        catch (PlatformNotSupportedException e)
        {
            throw new HostNotSupportedException(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new LinuxVmException($"Creating the temporary disk failed: {e.Message}", e);
        }
    }

    private ValueTask DetachAsync()
    {
        lock (_lock)
        {
            _attached = false;
            if (!_disposed)
                return ValueTask.CompletedTask;
        }
        return DeleteAsync();
    }

    /// <summary>Closing the file deletes it, which can take a while for a big one: not on the caller's thread.</summary>
    private ValueTask DeleteAsync() => new(Task.Run(_file.Stream.Dispose));

    /// <summary>One VM's use of the disk. Disposing it again, after another VM took the disk, does nothing.</summary>
    internal sealed class Attachment(TempDisk disk) : IAsyncDisposable
    {
        private int _ended;

        /// <summary>Where openvmm opens the file.</summary>
        public string Path => disk._file.Path;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _ended, 1) == 0 ? disk.DetachAsync() : ValueTask.CompletedTask;
    }
}
