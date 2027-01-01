using System.Runtime.Versioning;
using MicroVM.Agent;

namespace MicroVM.UnitTests.Agent;

[SupportedOSPlatform("linux")] // for the analyzer: what is tested here runs anywhere
public class HelperCallTests
{
    /// <summary>
    /// The host begins its next call as soon as it has the last frame of this one. In a busy guest that can be before the
    /// write of that frame has returned, and must not pass for a host that is gone.
    /// </summary>
    [Fact]
    public async Task TheNextCallMayArriveBeforeTheWriteOfTheLastFrameReturns()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        QuickHost host = new(Frames.String(FrameType.ReadFile, "/next"));
        using Call call = new(new FrameStream(host));
        Task<Frame?> next = call.ReadAsync();
        Task answer = call.AnswerAsync();

        Assert.Equal(FrameType.ReadFile, (await next.WaitAsync(ct))?.Type);
        Assert.False(answer.IsCompleted);
        host.EndWrite();
        await answer.WaitAsync(ct);
    }

    private sealed class Call(FrameStream frames) : HelperCall(frames)
    {
        public Task<Frame?> ReadAsync() => ReadFramesAsync();

        public Task AnswerAsync() => SendLastAsync(new Exited(0, "").Encode());
    }

    /// <summary>Sends <paramref name="next"/> once it is written to, while that write still goes on.</summary>
    private sealed class QuickHost(ReadOnlyMemory<byte> next) : MemoryStream
    {
        private readonly TaskCompletionSource _written = new();
        private readonly TaskCompletionSource _writeEnded = new();

        public void EndWrite() => _writeEnded.SetResult();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await _written.Task.WaitAsync(cancellationToken);
            next.CopyTo(buffer);
            return next.Length;
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            _written.SetResult();
            await _writeEnded.Task.WaitAsync(cancellationToken);
        }
    }
}
