using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace MicroVM.UnitTests;

/// <summary>A clock that stands still until the test moves it, and knows for how long the code waits.</summary>
internal sealed class TestClock : FakeTimeProvider
{
    private readonly Channel<TimeSpan> _waits = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        ITimer timer = base.CreateTimer(callback, state, dueTime, period);
        _waits.Writer.TryWrite(dueTime);
        return timer;
    }

    /// <summary>
    /// Lets this much time pass once the code has begun to wait for exactly that long. For a timeout that every call
    /// starts, use <see cref="FakeTimeProvider.Advance"/> at the right moment instead.
    /// </summary>
    public async Task PassAsync(TimeSpan wait)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        while (true)
        {
            Task<TimeSpan> next = _waits.Reader.ReadAsync(ct).AsTask();
            if (await next.WaitAsync(TimeSpan.FromSeconds(10), ct) == wait)
                break;
        }
        Advance(wait);
    }
}
