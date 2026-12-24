using MicroVM.Hosting;

namespace MicroVM.UnitTests.Hosting;

public class TextSignalTests
{
    static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    [Theory]
    [InlineData("agent: listening")]
    [InlineData("noise\nagent: listening on port 1\n")]
    [InlineData("agent: lagent: listening")] // starts over at a second 'a'
    public void SeesTheTextInOnePieceOrMany(string output)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(output);
        TextSignal whole = new("agent: listening");
        TextSignal split = new("agent: listening");

        whole.Append(bytes);
        foreach (byte b in bytes)
            split.Append([b]);

        Assert.True(whole.Seen);
        Assert.True(split.Seen);
    }

    [Fact]
    public void DoesNotSeeOtherText()
    {
        TextSignal signal = new("agent: listening");
        signal.Append("agent: listenin"u8);
        signal.Append(" agent; listening"u8);
        Assert.False(signal.Seen);
    }

    [Fact]
    public async Task TheTextEndsADelay()
    {
        TextSignal signal = new("ready");
        Task delay = signal.DelayAsync(Long, signal.Seen, TestContext.Current.CancellationToken);
        Assert.False(delay.IsCompleted);

        signal.Append("ready"u8);

        await delay.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ATextThatCameDuringTheLastAttemptSkipsTheDelay()
    {
        TextSignal signal = new("ready");
        bool seenBefore = signal.Seen;
        signal.Append("ready"u8);
        await signal
            .DelayAsync(Long, seenBefore, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ATextSeenEarlierDoesNotSkipTheDelayAndCancellingEndsIt()
    {
        TextSignal signal = new("ready");
        signal.Append("ready"u8);
        using CancellationTokenSource stop = new();

        Task delay = signal.DelayAsync(Long, signal.Seen, stop.Token);
        Assert.False(delay.IsCompleted);
        await stop.CancelAsync();

        await delay.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
