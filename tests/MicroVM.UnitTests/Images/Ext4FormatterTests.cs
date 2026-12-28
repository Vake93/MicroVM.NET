using System.Globalization;

namespace MicroVM.UnitTests.Images;

public class Ext4FormatterTests
{
    private const long MiB = 1L << 20;
    private const long GiB = 1L << 30;

    private static IReadOnlyList<(long Offset, byte[] Data)> Build(long size) =>
        Ext4Formatter.Build(size, Guid.NewGuid().ToByteArray(), DateTimeOffset.UtcNow);

    [Theory]
    [InlineData(Ext4Formatter.MinSize - 1)]
    [InlineData(Ext4Formatter.MaxSize + 1)]
    public void OtherSizesAreRejected(long size) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Build(size));

    [Theory]
    [InlineData(Ext4Formatter.MinSize, 64)]
    [InlineData(20 * GiB, 64)]
    [InlineData(Ext4Formatter.MaxSize, 3 * 1024)]
    public void LittleIsWrittenAndAllOfItOnTheDisk(long size, int atMostKiB)
    {
        IReadOnlyList<(long Offset, byte[] Data)> writes = Build(size);
        Assert.InRange(writes.Sum(w => w.Data.Length), 1, atMostKiB * 1024);
        long end = 0;
        foreach ((long offset, byte[] data) in writes)
        {
            Assert.InRange(offset, end, size);
            end = offset + data.Length;
        }
        Assert.InRange(end, 1, size);
    }

    /// <summary>
    /// e2fsck checks every checksum, count and bitmap; -n makes it report problems ("Fix? no") instead of repairing
    /// them. The sizes: the smallest, one with a short last group, one whose last group is too small to use, the limit
    /// between those two, one with
    /// an odd number of bytes, one with several blocks of group descriptors, and the largest.
    /// </summary>
    [Fact]
    [Trait("Category", "Docker")]
    public async Task E2fsckFindsNoErrors()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await Docker.SkipUnlessLinuxAsync(ct);
        long[] sizes =
        [
            Ext4Formatter.MinSize,
            300 * MiB,
            GiB + MiB,
            GiB + 1027 * 4096,
            GiB + 1028 * 4096,
            5 * GiB + 12345,
            200 * GiB,
            Ext4Formatter.MaxSize,
        ];
        string dir = Directory.CreateTempSubdirectory("microvm-ext4-").FullName;
        try
        {
            // The disks are put together in the container, where the zeros between the writes take up no space.
            StringBuilder script = new("set -e; apk add -q --no-cache e2fsprogs >/dev/null\n");
            foreach (long size in sizes)
            {
                script.Append(CultureInfo.InvariantCulture, $"truncate -s {size} /x\n");
                foreach ((long offset, byte[] data) in Build(size))
                {
                    string name = $"{size}-{offset}";
                    await File.WriteAllBytesAsync(Path.Combine(dir, name), data, ct);
                    script.Append(
                        CultureInfo.InvariantCulture,
                        $"dd if=/img/{name} of=/x bs=4096 seek={offset / 4096} conv=notrunc 2>/dev/null\n"
                    );
                }
                script.Append(
                    CultureInfo.InvariantCulture,
                    $"echo '== {size}'; e2fsck -fn /x 2>&1 || echo \"exit code $?\"; rm /x\n"
                );
            }
            string output = await Docker.RunInImageAsync(dir, "alpine:3.22", $"{script}", ct);
            TestContext.Current.TestOutputHelper?.WriteLine(output);
            Assert.Equal(sizes.Length, output.Split("Pass 5: ").Length - 1);
            Assert.DoesNotContain("exit code", output, StringComparison.Ordinal);
            Assert.DoesNotContain("? no", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
