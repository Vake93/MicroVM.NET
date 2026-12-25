namespace MicroVM.Images;

/// <summary>The agent binary, and the first 12 hex digits of its SHA-256, which name the archives made from it.</summary>
internal sealed record AgentBinary(string Path, string Hash)
{
    /// <summary>Hashes the file as a stream, so a start that finds its archive cached never holds the agent in memory.</summary>
    public static async Task<AgentBinary> ReadAsync(string path, CancellationToken ct)
    {
        FileStream file = BlobStore.OpenRead(path);
        await using ConfiguredAsyncDisposable fileScope = file.ConfigureAwait(false);
        byte[] hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
        return new AgentBinary(path, Digest.FromHash(hash).Hex[..12]);
    }
}

/// <summary>
/// Our initramfs, a cpio archive with /init (the agent), device nodes and mount points. The nodes must exist before the
/// agent mounts devtmpfs: .NET opens /dev/urandom at startup, and if it's missing, secure random fails for good.
/// </summary>
internal static class AgentArchive
{
    /// <summary>Where the agent finds or mounts the image.</summary>
    public const string Rootfs = "rootfs";

    public static async Task WriteAsync(
        CpioWriter cpio,
        AgentBinary agent,
        bool imageFollows,
        CancellationToken ct
    )
    {
        FileStream init = BlobStore.OpenRead(agent.Path);
        await using ConfiguredAsyncDisposable initScope = init.ConfigureAwait(false);
        await WriteAsync(cpio, init, init.Length, imageFollows, ct).ConfigureAwait(false);
    }

    /// <param name="imageFollows">
    /// The image follows under /rootfs in a second archive that creates /rootfs; otherwise this archive creates an
    /// empty one. Not both: a second /rootfs entry would replace the image root's mtime.
    /// </param>
    /// <param name="init">The agent binary, streamed from its position for <paramref name="initSize"/> bytes.</param>
    public static async Task WriteAsync(
        CpioWriter cpio,
        Stream init,
        long initSize,
        bool imageFollows,
        CancellationToken ct
    )
    {
        const uint dir = CpioWriter.TypeDir | 0x1ED; // 0755
        string[] dirs = imageFollows
            ? ["dev", "proc", "sys", "tmp"]
            : ["dev", "proc", "sys", "tmp", Rootfs];
        foreach (string d in dirs)
            cpio.WriteHeader(d, dir, 0, 0, 2, 0, 0, cpio.NewIno());
        void CharDevice(string path, uint mode, uint major, uint minor) =>
            cpio.WriteHeader(
                path,
                CpioWriter.TypeChar | mode,
                0,
                0,
                1,
                0,
                0,
                cpio.NewIno(),
                major,
                minor
            );

        CharDevice("dev/console", 0x180, 5, 1); // 0600
        const uint everyone = 0x1B6; // 0666
        CharDevice("dev/null", everyone, 1, 3);
        CharDevice("dev/zero", everyone, 1, 5);
        CharDevice("dev/random", everyone, 1, 8);
        CharDevice("dev/urandom", everyone, 1, 9);
        cpio.WriteHeader("init", CpioWriter.TypeFile | 0x1ED, 0, 0, 1, 0, initSize, cpio.NewIno());
        await cpio.WriteDataAsync(init, initSize, ct).ConfigureAwait(false);
        cpio.WriteTrailer();
    }
}
