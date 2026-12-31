namespace MicroVM.Agent;

/// <summary>
/// One ReadFile or WriteFile call. A <see cref="FileHelper"/> does the work and speaks the same frames, so they only pass
/// through here. One that is still busy when the call ends is killed.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class FileCall(FrameStream frames) : HelperCall(frames)
{
    /// <returns>The first frame of the host's next call on this connection; null once the host has closed it.</returns>
    public async Task<Frame?> RunAsync(HelperPool helpers, Frame call)
    {
        Helper helper;
        try
        {
            helper = helpers.TakeForFiles();
        }
        catch (InvalidOperationException e)
        {
            return await SendNoHelperAsync(e).ConfigureAwait(false);
        }

        _ = RefillAsync(helpers);
        Task<Frame?> reader = ReadFramesAsync();
        Task content = Task.CompletedTask;
        bool answered = false;
        bool reusable = false;
        try
        {
            await helper.GiveAsync(Whole(call.Type, call.Payload), HostGone).ConfigureAwait(false);
            helper.EnlargePipes();
            if (call.Type == FrameType.WriteFile) // otherwise the helper would take it for the next task
                content = WriteInputAsync(chunk => PassOnAsync(helper, chunk));
            reusable = await PassAnswerOnAsync(helper).ConfigureAwait(false);
            answered = true;
        }
        catch (OperationCanceledException) when (HostGone.IsCancellationRequested)
        {
            return null; // the host closed the connection
        }
        finally
        {
            if (!reusable && !helper.Process.HasExited)
                _ = Native.kill(helper.Process.Id, Native.SIGKILL);
            if (!answered)
            {
                await StopReadingAsync().ConfigureAwait(false);
                await reader.ConfigureAwait(false);
            }
            Input.Complete();
            await content.ConfigureAwait(false);
            if (reusable)
                helpers.Return(helper);
            else
                helper.Dispose();
        }
        return await reader.ConfigureAwait(false);
    }

    private static ReadOnlyMemory<byte> Whole(FrameType type, byte[] payload)
    {
        byte[] frame = new byte[Frames.DataOffset + payload.Length];
        payload.CopyTo(frame, Frames.DataOffset);
        return Frames.DataInPlace(type, frame, payload.Length);
    }

    /// <summary>How many bytes at the start are whole frames, and the exit code if the last of them is Exited.</summary>
    private static (int Length, int? ExitCode) WholeFrames(ReadOnlySpan<byte> bytes)
    {
        int length = 0;
        while (bytes.Length - length >= Frames.HeaderSize)
        {
            (uint size, FrameType type) = Frames.ReadHeader(bytes[length..]);
            int end = length + sizeof(uint) + (int)size;
            if (end > bytes.Length)
                break;
            if (type == FrameType.Exited)
                return (end, Exited.Decode(bytes[(length + Frames.HeaderSize)..end]).ExitCode);
            length = end;
        }
        return (length, null);
    }

    private async Task<bool> PassOnAsync(Helper helper, byte[]? chunk)
    {
        const int Small = 4096;
        try
        {
            if (chunk is null)
                await helper
                    .Input.WriteAsync(Frames.Empty(FrameType.CloseStdin), HostGone)
                    .ConfigureAwait(false);
            else if (chunk.Length <= Small)
                await helper
                    .Input.WriteAsync(Whole(FrameType.Stdin, chunk), HostGone)
                    .ConfigureAwait(false);
            else // a second write takes less time than a copy
            {
                await helper
                    .Input.WriteAsync(Frames.Header(FrameType.Stdin, chunk.Length), HostGone)
                    .ConfigureAwait(false);
                await helper.Input.WriteAsync(chunk, HostGone).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return false; // it failed, and its answer says why
        }
    }

    /// <summary>Returns whether the helper can copy another file.</summary>
    private async Task<bool> PassAnswerOnAsync(Helper helper)
    {
        Stream answer = helper.Process.StandardOutput.BaseStream;
        byte[] buffer = new byte[Frames.DataOffset + AgentProtocol.OutputChunk]; // the helper's largest frame
        int length = 0;
        int n;
        while (
            (n = await answer.ReadAsync(buffer.AsMemory(length), HostGone).ConfigureAwait(false))
            > 0
        )
        {
            length += n;
            (int whole, int? exitCode) = WholeFrames(buffer.AsSpan(0, length));
            ReadOnlyMemory<byte> frames = buffer.AsMemory(0, whole);
            if (exitCode is { } code)
            {
                await SendLastAsync(frames).ConfigureAwait(false);
                return code == 0;
            }
            if (whole == 0)
            {
                if (length == buffer.Length)
                    throw new InvalidDataException("The file helper sent too large a frame.");
                continue;
            }
            await SendAsync(frames).ConfigureAwait(false);
            buffer.AsSpan(whole, length - whole).CopyTo(buffer);
            length -= whole;
        }

        // Killed, for example because memory ran out.
        await helper.Process.WaitForExitAsync(HostGone).ConfigureAwait(false);
        await SendLastAsync(new Exited(Math.Max(helper.Process.ExitCode, 1), "").Encode())
            .ConfigureAwait(false);
        return false;
    }
}
