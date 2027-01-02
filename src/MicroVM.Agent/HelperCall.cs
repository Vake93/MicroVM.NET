namespace MicroVM.Agent;

/// <summary>
/// A call that a <see cref="Helper"/> answers. The host's frames are read all the time and never wait for the helper, so
/// signals and a close get through whatever it does.
/// </summary>
[SupportedOSPlatform("linux")]
internal abstract class HelperCall(FrameStream frames) : IDisposable
{
    private static readonly TimeSpan RefillDelay = TimeSpan.FromMilliseconds(10);

    private readonly CancellationTokenSource _hostGone = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _answered = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Held while a frame of the host is handled, so none still uses the helper once the call has ended.
    private readonly Lock _handling = new();
    private bool _ended;

    /// <summary>
    /// Cancelled once the connection has ended or this call has given up on it, but not when the host goes on to its next
    /// call.
    /// </summary>
    protected CancellationToken HostGone => _hostGone.Token;

    /// <summary>The host's Stdin frames.</summary>
    protected InputWindow Input { get; } = new();

    public virtual void Dispose()
    {
        _hostGone.Dispose();
        _stop.Dispose();
    }

    protected Task SendAsync(ReadOnlyMemory<byte> frame) => frames.WriteAsync(frame, HostGone);

    /// <summary>Exited, the call's last frame, with what comes before it.</summary>
    protected async Task SendLastAsync(ReadOnlyMemory<byte> frame)
    {
        lock (_handling)
            _ended = true; // before the host can answer it with another call
        await frames.WriteAsync(frame, HostGone, last: true).ConfigureAwait(false);
        _answered.TrySetResult();
    }

    /// <summary>Ends a call that can't be set up, in place of its run. Returns what that would.</summary>
    public async Task<Frame?> RefuseAsync(string reason)
    {
        await SendLastAsync(new Exited(125, reason).Encode()).ConfigureAwait(false);
        return await ReadFramesAsync().ConfigureAwait(false);
    }

    /// <summary>There is no helper, and none can be started.</summary>
    protected Task<Frame?> SendNoHelperAsync(InvalidOperationException e) =>
        RefuseAsync("the guest could not create a process: " + e.Message);

    /// <summary>
    /// Replaces the helper that this call took: once it is answered, or soon if it takes longer. Until then the CPU is for
    /// the call.
    /// </summary>
    protected async Task RefillAsync(HelperPool helpers)
    {
        await Task.WhenAny(_answered.Task, Task.Delay(RefillDelay)).ConfigureAwait(false);
        helpers.Refill();
    }

    /// <summary>
    /// Reads the host's frames until the connection ends (null): the host is gone, or has given up. Or, after the last
    /// frame of this call, until the host's next call. Never throws.
    /// </summary>
    protected async Task<Frame?> ReadFramesAsync()
    {
        bool hostGone = true;
        try
        {
            while (await frames.ReadAsync(_stop.Token).ConfigureAwait(false) is { } f)
            {
                lock (_handling)
                {
                    if (!_ended)
                    {
                        Handle(f);
                        continue;
                    }
                }
                if (Frames.StartsCall(f.Type))
                {
                    hostGone = false; // the write of this call's last frame may not have returned yet
                    return f;
                }
                // Otherwise the host sent it before it had this call's last frame.
            }
        }
        catch (Exception e) when (GuestAgentService.IsGone(e) || e is OperationCanceledException)
        { }
        catch (InvalidDataException e)
        {
            GuestAgentService.LogBrokenProtocol(e);
        }
        finally
        {
            Input.Complete();
            if (hostGone)
                await _hostGone.CancelAsync().ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>Ends <see cref="ReadFramesAsync"/>, and the connection with it, before the call was answered.</summary>
    protected Task StopReadingAsync() => _stop.CancelAsync();

    protected virtual void Handle(Frame f)
    {
        switch (f.Type)
        {
            case FrameType.Stdin:
                Input.Add(f.Payload);
                break;
            case FrameType.CloseStdin:
                Frames.ReadEmpty(f.Payload);
                Input.AddEnd();
                break;
            default:
                throw new InvalidDataException($"Unexpected frame type {f.Type} in a call.");
        }
    }

    /// <summary>
    /// Passes the host's input to <paramref name="write"/>, null for its end, and gives each chunk's place in the window
    /// back to the host. Once that returned false, nobody reads it any more and the rest is discarded. Never throws.
    /// </summary>
    protected async Task WriteInputAsync(Func<byte[]?, Task<bool>> write)
    {
        bool open = true;
        try
        {
            await foreach (byte[]? chunk in Input.ReadAllAsync().ConfigureAwait(false))
            {
                if (open)
                    open = await write(chunk).ConfigureAwait(false);
                if (chunk is null)
                    continue;
                frames.Reuse(chunk);
                if (Input.Taken() is > 0 and uint count)
                    await SendAsync(Frames.UInt(FrameType.StdinTaken, count)).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (GuestAgentService.IsGone(e) || e is OperationCanceledException)
        { }
    }
}
