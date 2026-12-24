using System.Text;

namespace MicroVM.Hosting;

/// <summary>
/// Notices when a text appears in some output, to end a polling delay early. A timer can't: Windows rounds even a
/// 1 ms delay up to about 16 ms. Only a hint: the text may never come, so callers keep polling.
/// </summary>
internal sealed class TextSignal(string text)
{
    readonly byte[] _text = Encoding.ASCII.GetBytes(text);
    readonly TaskCompletionSource _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _matched;

    public bool Seen => _seen.Task.IsCompleted;

    /// <summary>The next piece of output, from one thread at a time. The text may be split across pieces.</summary>
    public void Append(ReadOnlySpan<byte> output)
    {
        if (Seen)
            return;
        foreach (byte b in output)
        {
            if (b != _text[_matched])
                _matched = 0;
            if (b == _text[_matched] && ++_matched == _text.Length)
            {
                _seen.TrySetResult();
                return;
            }
        }
    }

    /// <summary>
    /// The delay before another attempt. It ends early if the text appears, or did during the last attempt:
    /// <paramref name="seenBefore"/> is <see cref="Seen"/> from before that attempt. Cancelling
    /// <paramref name="ct"/> ends it too, without an exception.
    /// </summary>
    public Task DelayAsync(TimeSpan delay, bool seenBefore, CancellationToken ct)
    {
        Task timer = Task.Delay(delay, ct);
        return seenBefore ? Task.WhenAny(timer) : Task.WhenAny(_seen.Task, timer);
    }
}
