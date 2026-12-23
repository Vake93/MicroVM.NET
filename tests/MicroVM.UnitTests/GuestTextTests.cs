namespace MicroVM.UnitTests;

public class GuestTextTests
{
    [Theory]
    [InlineData("plain ü 日本 text", "plain ü 日本 text")]
    [InlineData("a\tb\nc", "a\tb\nc")]
    [InlineData("a\r\nb\r\r\nc\rd", "a\nb\nc\nd")]
    [InlineData("\e[1;31mred\e[0m", "red")] // colours
    [InlineData("\e[2J\e[H\e[?25lx", "x")] // clear the screen, move and hide the cursor
    [InlineData("\e]0;title\ax\e]8;;http://h\e\\link", "xlink")] // window title, hyperlink
    [InlineData("\e(Bx\ecy\e7z", "xyz")] // character set, reset, save the cursor
    [InlineData("a\e", "a?")] // a lone ESC at the end
    [InlineData("\e\e[31mx", "?x")]
    [InlineData("\e]0;never closed", "0;never closed")] // must not swallow the rest
    [InlineData("a\0b\bc\u007fd\u009be", "a?b?c?d?e")]
    public void CleanRemovesWhatATerminalWouldActOn(string text, string expected)
    {
        string clean = GuestText.Clean(text);
        Assert.Equal(expected, clean);
        Assert.Equal(clean, GuestText.Clean(clean));
    }

    /// <summary>Unfinished sequences, repeated: the time must grow with the length, not its square.</summary>
    [Theory]
    [InlineData("\e]")]
    [InlineData("\e[1")]
    [InlineData("\r")]
    public async Task HostileTextTakesLinearTime(string part) =>
        await Task.Run(() => GuestText.Clean(string.Concat(Enumerable.Repeat(part, 1_000_000))))
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    [Fact]
    public void ExceptionsCarryCleanText()
    {
        VmFailedException e = new("failed: \e[31mx", "\e[1mpanic\e[0m\r\n");
        Assert.Equal("failed: x", e.Message);
        Assert.Equal("panic\n", e.CleanConsoleTail);
        Assert.Equal("\e[1mpanic\e[0m\r\n", e.ConsoleTail);
    }
}
