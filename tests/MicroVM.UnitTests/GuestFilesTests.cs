using System.Security.Cryptography;

namespace MicroVM.UnitTests;

/// <summary>What WriteFileAsync and ReadFileAsync refuse before the guest hears of it.</summary>
public class GuestFilesTests
{
    [Theory]
    [InlineData("")]
    [InlineData("etc/hosts")]
    [InlineData("/etc/ho\0sts")]
    public void APathThatIsNotAbsoluteOrHasANulIsRefused(string path)
    {
        Assert.Throws<ArgumentException>(() => GuestFiles.ThrowIfInvalid(path));
        Assert.Throws<ArgumentException>(() => GuestFiles.ToMessage(path, null));
    }

    /// <summary>However the content arrives: an app's own ILinuxVm may write it in any of these ways.</summary>
    [Fact]
    public async Task ContentOverTheLimitIsRefused()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] two = [1, 2];
        Func<Stream, Task>[] writes =
        [
            s => Task.Run(() => s.Write(two, 0, 2), ct),
            s => Task.Run(() => s.Write(two.AsSpan()), ct),
            s => s.WriteAsync(two, 0, 2, ct),
            s => s.WriteAsync(two.AsMemory(), ct).AsTask(),
            s =>
                Task.Run(
                    () =>
                    {
                        s.WriteByte(1);
                        s.WriteByte(2);
                    },
                    ct
                ),
        ];
        foreach (Func<Stream, Task> write in writes)
        {
            using GuestFiles.LimitedContent content = new("/x", maxBytes: 3);
            await write(content);
            LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() => write(content));
            Assert.StartsWith(
                "Could not read /x in the guest: it is larger than 3 bytes.",
                e.Message,
                StringComparison.Ordinal
            );
            Assert.InRange(content.Length, 2, 3);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1000, 1000)] // in one write
    [InlineData(5000, 1)]
    [InlineData(5_000_000, 61_440)]
    [InlineData(5_000_000, 700_001)]
    public async Task ContentInMemoryIsWhatWasWritten(int size, int perWrite)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] all = RandomNumberGenerator.GetBytes(size);
        using GuestFiles.LimitedContent content = new("/x", maxBytes: size);
        for (int at = 0; at < size; at += perWrite)
            await content.WriteAsync(all.AsMemory(at, Math.Min(perWrite, size - at)), ct);
        Assert.Equal(size, content.Length);
        Assert.Equal(all, content.ToArray());
    }

    [Fact]
    public void OwnerAndModeAreChecked()
    {
        Assert.Throws<ArgumentException>(() =>
            GuestFiles.ToMessage("/x", new GuestFileOptions { Owner = "a\0b" })
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GuestFiles.ToMessage("/x", new GuestFileOptions { Mode = (UnixFileMode)0x1000 })
        );
    }

    [Fact]
    public void OptionsLeftOutAreSentAsSuch()
    {
        Assert.Equal(new("/x", "", null), GuestFiles.ToMessage("/x", null));
        Assert.Equal(new("/x", "", null), GuestFiles.ToMessage("/x", new GuestFileOptions()));
        Assert.Equal(
            new("/x", "app", 0x1ED),
            GuestFiles.ToMessage(
                "/x",
                new GuestFileOptions { Owner = "app", Mode = (UnixFileMode)0x1ED }
            )
        );
    }
}
