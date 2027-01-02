using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// Copies files into and out of the guest. A helper process of the agent does the work; disposing the call before the end
/// kills it.
/// </summary>
internal static class GuestFiles
{
    /// <summary>For ReadFileAsync into memory without a limit of the caller's: the guest decides how long a file is.</summary>
    public const int DefaultMaxRead = 64 * 1024 * 1024;

    /// <summary>The helper writes one line at most.</summary>
    private const int MaxError = 64 * 1024;

    public static Task ReadAsync(
        LinuxVm vm,
        string path,
        Stream destination,
        CancellationToken ct
    ) =>
        CopyAsync(
            vm,
            Frames.String(FrameType.ReadFile, path),
            stdinClosed: false,
            "read",
            path,
            p => p.Stdout.CopyToAsync(destination, AgentProtocol.OutputChunk, ct),
            ct
        );

    public static Task WriteAsync(
        LinuxVm vm,
        WriteFile file,
        ReadOnlyMemory<byte> content,
        CancellationToken ct
    )
    {
        if (content.Length > AgentProtocol.OutputChunk)
            return WriteAsync(
                vm,
                file,
                (stdin, end) => stdin.WriteAsync(content, end).AsTask(),
                ct
            );
        // Little enough to go out whole with the call. The agent reports no single frame as taken (StdinTaken).
        ReadOnlyMemory<byte> call = Frames.Join(
            file.Encode(),
            content.IsEmpty ? default : Frames.Data(FrameType.Stdin, content.Span),
            Frames.Empty(FrameType.CloseStdin)
        );
        return CopyAsync(
            vm,
            call,
            stdinClosed: true,
            "write",
            file.Path,
            _ => Task.CompletedTask,
            ct
        );
    }

    /// <summary><paramref name="copyTo"/> writes the content to the stream it is given.</summary>
    public static Task WriteAsync(
        LinuxVm vm,
        WriteFile file,
        Func<Stream, CancellationToken, Task> copyTo,
        CancellationToken ct
    ) =>
        CopyAsync(
            vm,
            file.Encode(),
            stdinClosed: false,
            "write",
            file.Path,
            p => SendAsync(p, copyTo, ct),
            ct
        );

    /// <summary>An absolute Linux path. The guest resolves it, ".." and symlinks included.</summary>
    public static void ThrowIfInvalid(string guestPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(guestPath);
        if (guestPath[0] != '/')
            throw new ArgumentException(
                $"Guest path '{guestPath}' must be absolute (start with /).",
                nameof(guestPath)
            );
        if (guestPath.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException(
                "The guest path contains a NUL character.",
                nameof(guestPath)
            );
    }

    public static WriteFile ToMessage(string guestPath, GuestFileOptions? options)
    {
        ThrowIfInvalid(guestPath);
        string owner = options?.Owner ?? "";
        if (owner.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("Owner contains a NUL character.", nameof(options));
        const UnixFileMode All = (UnixFileMode)0xFFF; // 07777
        if (options?.Mode is { } mode && (mode & ~All) != 0)
            throw new ArgumentOutOfRangeException(
                nameof(options),
                mode,
                "Mode has bits that aren't a file mode's."
            );
        return new WriteFile(guestPath, owner, (uint?)options?.Mode);
    }

    private static async Task CopyAsync(
        LinuxVm vm,
        ReadOnlyMemory<byte> call,
        bool stdinClosed,
        string verb,
        string path,
        Func<AgentProcess, Task> copyContent,
        CancellationToken ct
    )
    {
        try
        {
            AgentProcess p = await AgentProcess
                .StartFileCallAsync(vm, call, stdinClosed, ct)
                .ConfigureAwait(false);
            await using ConfiguredAsyncDisposable pScope = p.ConfigureAwait(false);
            await copyContent(p).ConfigureAwait(false);
            await ThrowIfFailedAsync(p, verb, path, ct).ConfigureAwait(false);
        }
        catch (ProcessStartException e) // the caller started no command
        {
            throw new LinuxVmException($"Could not {verb} {path} in the guest: {e.Message}");
        }
    }

    private static async Task SendAsync(
        AgentProcess p,
        Func<Stream, CancellationToken, Task> copyTo,
        CancellationToken ct
    )
    {
        using CancellationTokenSource over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task copy = copyTo(p.StandardInput, over.Token);
        Task<int> exit = p.WaitForExitAsync(CancellationToken.None);
        exit.ObserveFault();
        // The caller's stream may have nothing to read for long, so don't leave it to the next write to notice an exit.
        if (await Task.WhenAny(copy, exit).ConfigureAwait(false) == exit)
            await over.CancelAsync().ConfigureAwait(false);
        try
        {
            await copy.ConfigureAwait(false);
            // The end of the file. Only once all of it was sent: after a failure the helper is killed instead.
            await p.StandardInput.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            if (!p.HasExited)
                throw;
            // The helper failed early or the VM ended: the exit says why.
        }
    }

    private static async Task ThrowIfFailedAsync(
        AgentProcess p,
        string verb,
        string path,
        CancellationToken ct
    )
    {
        int exitCode = await p.WaitForExitAsync(ct).ConfigureAwait(false);
        if (exitCode == 0)
            return;
        using CancellationTokenSource tooBig = CancellationTokenSource.CreateLinkedTokenSource(ct);
        string why = await p
            .Stderr.ReadTextAsync(MaxError, "standard error", tooBig)
            .ConfigureAwait(false);
        if (why.Length == 0)
            why = $"The helper process ended with exit code {exitCode}.";
        string message = GuestText.Clean($"Could not {verb} {path} in the guest: {why}");
        // The types that System.IO.File throws for the same.
        throw exitCode switch
        {
            AgentProtocol.FileNotFound => new FileNotFoundException(message, path),
            AgentProtocol.FileNotPermitted => new UnauthorizedAccessException(message),
            _ => new LinuxVmException(message),
        };
    }

    /// <summary>
    /// Takes a file's content up to a limit; the write that goes over it throws, which ends the read. It keeps the content
    /// in pieces: one array that grows would be copied again and again, and take several times the file's size.
    /// </summary>
    internal sealed class LimitedContent(string path, int maxBytes) : ChunkedWriteStream
    {
        private const int MaxPiece = 1024 * 1024;

        private readonly List<byte[]> _pieces = [];
        private int _length;
        private int _free; // at the end of the last piece

        public override long Length => _length;

        public byte[] ToArray()
        {
            if (_pieces.Count == 1 && _free == 0)
                return _pieces[0]; // a small file, which came in one chunk
            byte[] content = GC.AllocateUninitializedArray<byte>(_length);
            int at = 0;
            foreach (byte[] piece in _pieces)
            {
                int n = Math.Min(piece.Length, _length - at);
                piece.AsSpan(0, n).CopyTo(content.AsSpan(at));
                at += n;
            }
            return content;
        }

        protected override Task SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
        {
            int left = maxBytes - _length;
            if (chunk.Length > left)
                throw new LinuxVmException(
                    $"Could not read {path} in the guest: it is larger than {maxBytes} bytes. Pass a larger maxBytes, or read it into a stream."
                );
            while (!chunk.IsEmpty)
            {
                if (_free == 0)
                {
                    // As much as there is already, so that many small writes don't make many pieces.
                    _free = Math.Max(chunk.Length, Math.Min(Math.Min(_length, MaxPiece), left));
                    _pieces.Add(GC.AllocateUninitializedArray<byte>(_free));
                }
                int n = Math.Min(chunk.Length, _free);
                chunk.Span[..n].CopyTo(_pieces[^1].AsSpan(^_free));
                chunk = chunk[n..];
                _free -= n;
                _length += n;
            }
            return Task.CompletedTask;
        }
    }
}
