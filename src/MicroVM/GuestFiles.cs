using MicroVM.Agent;

namespace MicroVM;

/// <summary>
/// Copies files into and out of the guest. For each one the agent runs a helper process, whose standard streams carry
/// the content; disposing the call before the end kills it.
/// </summary>
internal static class GuestFiles
{
    // The helper's exit codes, the same as a shell's.
    private const int NotFound = 127;
    private const int NotPermitted = 126;

    /// <summary>The helper writes one line at most.</summary>
    private const int MaxError = 64 * 1024;

    private const int BufferSize = AgentProtocol.MaxChunk;

    public static async Task ReadAsync(
        RunningVm vm,
        string path,
        Stream destination,
        CancellationToken ct
    )
    {
        AgentProcess p = await StartAsync(
                vm,
                Frames.String(FrameType.ReadFile, path),
                "read",
                path,
                ct
            )
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable pScope = p.ConfigureAwait(false);
        await p.Stdout.CopyToAsync(destination, BufferSize, ct).ConfigureAwait(false);
        await ThrowIfFailedAsync(p, "read", path, ct).ConfigureAwait(false);
    }

    /// <summary><paramref name="copyTo"/> writes the content to the stream it is given.</summary>
    public static async Task WriteAsync(
        RunningVm vm,
        WriteFile file,
        Func<Stream, CancellationToken, Task> copyTo,
        CancellationToken ct
    )
    {
        AgentProcess p = await StartAsync(vm, file.Encode(), "write", file.Path, ct)
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable pScope = p.ConfigureAwait(false);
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
        await ThrowIfFailedAsync(p, "write", file.Path, ct).ConfigureAwait(false);
    }

    private static async Task<AgentProcess> StartAsync(
        RunningVm vm,
        ReadOnlyMemory<byte> call,
        string verb,
        string path,
        CancellationToken ct
    )
    {
        try
        {
            return await AgentProcess.StartFileCallAsync(vm, call, ct).ConfigureAwait(false);
        }
        catch (ProcessStartException e) // the caller started no command
        {
            throw new LinuxVmException($"Could not {verb} {path} in the guest: {e.Message}");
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
        throw new LinuxVmException(
            $"Could not {verb} {path} in the guest: {why}",
            exitCode switch
            {
                NotFound => new FileNotFoundException(null, path),
                NotPermitted => new UnauthorizedAccessException(),
                _ => null,
            }
        );
    }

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
}
