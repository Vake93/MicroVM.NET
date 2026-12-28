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
