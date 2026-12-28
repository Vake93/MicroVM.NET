using MicroVM.Images;

namespace MicroVM.Debug;

/// <summary>
/// Boots with the whole image in the initramfs instead of on an EROFS disk: to compare the two, or when an EROFS image
/// looks broken. The image is held in memory, and loses its extended attributes.
/// </summary>
internal static class InitramfsImage
{
    /// <summary>
    /// The same options with the image in the initramfs. Call it last: it checks the memory these options have.
    /// </summary>
    public static LinuxVmOptions WithInitramfsImage(this LinuxVmOptions options) =>
        options with
        {
            PrepareRootfs = async (pipeline, image, agent, ct) =>
            {
                PreparedImage prepared = await PrepareAsync(pipeline, image, agent, ct)
                    .ConfigureAwait(false);
                // The image's bytes in the archive: all of it but our own part, which is about as large as the agent.
                long imageBytes =
                    new FileInfo(prepared.InitrdPath).Length - new FileInfo(agent.Path).Length;
                CheckMemory(options.MemoryMb, Math.Max(0, imageBytes), image.Description);
                return prepared;
            },
        };

    private static async Task<PreparedImage> PrepareAsync(
        ImagePipeline pipeline,
        ResolvedImage image,
        AgentBinary agent,
        CancellationToken ct
    )
    {
        string path = pipeline.RootfsPath(
            $"{image.Id.Hex}-initramfs{ImagePipeline.InitramfsFormatVersion}-{agent.Hash}.cpio"
        );
        if (File.Exists(path))
            return new PreparedImage(image, path, DiskPath: null, Converted: false);
        await pipeline
            .ConvertAsync(
                image,
                path,
                async (flat, file, workCt) =>
                {
                    CpioWriter cpio = new(file);
                    await AgentArchive
                        .WriteAsync(cpio, agent, imageFollows: true, workCt)
                        .ConfigureAwait(false);
                    await flat.WriteAsync(new InitramfsWriter(cpio), workCt).ConfigureAwait(false);
                    cpio.WriteTrailer();
                },
                ct
            )
            .ConfigureAwait(false);
        return new PreparedImage(image, path, DiskPath: null, Converted: true);
    }

    /// <summary>The kernel unpacks the image into memory, and needs room for both copies while it does.</summary>
    private static void CheckMemory(int memoryMb, long imageBytes, string what)
    {
        long imageMb = (imageBytes + (1 << 20) - 1) >> 20;
        long needed = 2 * imageMb + LinuxVmOptions.MinMemoryMb;
        if (memoryMb < needed)
            throw new LinuxVmException(
                $"{what} needs at least {needed} MB of memory ({imageMb} MB image, held twice while unpacking, plus {LinuxVmOptions.MinMemoryMb} MB). MemoryMb is {memoryMb}."
            );
    }
}
