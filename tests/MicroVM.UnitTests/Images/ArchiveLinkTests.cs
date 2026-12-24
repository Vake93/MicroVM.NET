using MicroVM.Images;

namespace MicroVM.UnitTests.Images;

public class ArchiveLinkTests
{
    [Theory]
    [InlineData("a/layer.tar", "../b/layer.tar", "b/layer.tar")]
    [InlineData("a/b/layer.tar", "../../c/layer.tar", "c/layer.tar")]
    [InlineData("a/layer.tar", "other.tar", "a/other.tar")]
    [InlineData("layer.tar", "other.tar", "other.tar")]
    [InlineData("a/layer.tar", "./other.tar", "a/other.tar")]
    [InlineData("a//b///layer.tar", "..//c.tar", "a/c.tar")]
    [InlineData("a/layer.tar", "../../../b.tar", "b.tar")]
    [InlineData("a/layer.tar", "/b/layer.tar", "a/b/layer.tar")] // absolute is read as relative
    public void ResolveLinkFindsTheEntry(string from, string target, string expected) =>
        Assert.Equal(expected, ArchiveImageSource.ResolveLink(from, target));
}
