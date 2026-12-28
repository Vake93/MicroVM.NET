namespace MicroVM.Agent;

/// <summary>
/// A host command as the guest sees it: this binary, run by whoever types the command's name. It asks the host to run the
/// function of that name, and copies between the host and its own standard streams. If it is killed, its connection
/// closes, and the host cancels the function.
/// </summary>
/// <remarks>Plain blocking calls, because it has to start fast: a Socket and tasks would cost more than the call.</remarks>
[SupportedOSPlatform("linux")]
internal static unsafe class HostCommandProgram
{
    /// <summary>As for a command that could not be started.</summary>
    private const int Failed = 125;

    /// <summary>What a shell reports for a program that SIGPIPE ended.</summary>
    private const int BrokenPipe = 128 + 13;

    /// <summary>Room for a few output frames; none is larger than one chunk.</summary>
    private const int BufferSize = 3 * (Frames.DataOffset + AgentProtocol.MaxChunk);

    public static int Run(string name, string[] arguments)
    {
        try
        {
            ReadOnlyMemory<byte> start = new HostCommandStart(
                name,
                arguments,
                WorkingDirectory()
            ).Encode();
            int host = Connect();
            return host >= 0 && Native.WriteAll(host, start.Span) == 0
                ? CopyOutput(name, host)
                : Fail(name, "could not reach the host");
        }
        catch (InvalidOperationException) // from Encode
        {
            return Fail(name, "the arguments take more than 1 MiB");
        }
        catch (InvalidDataException e)
        {
            return Fail(name, e.Message);
        }
    }

    /// <summary>A connection to the host, or -1. Waits while the VM has as many host commands running as it may.</summary>
    private static int Connect()
    {
        int agent = UnixSocket.Connect(HostCommands.Socket);
        if (agent < 0)
            return -1;
        int host = UnixSocket.ReceiveFile(agent);
        Native.close(agent);
        return host;
    }

    /// <summary>Follows the host's frames until the command's exit code.</summary>
    private static int CopyOutput(string name, int host)
    {
        SemaphoreSlim? inputWanted = null;
        Span<byte> buffer = new(NativeMemory.Alloc(BufferSize), BufferSize); // freed by the exit
        int start = 0;
        int end = 0;
        while (true)
        {
            int size = FrameSize(buffer[start..end]);
            if (size == 0)
            {
                buffer[start..end].CopyTo(buffer);
                end -= start;
                start = 0;
                int n = Native.Read(host, buffer[end..]);
                if (n <= 0)
                    return Fail(name, "the connection to the host broke");
                end += n;
                continue;
            }
            Span<byte> payload = buffer.Slice(start, size)[Frames.HeaderSize..];
            FrameType type = Frames.ReadHeader(buffer[start..]).Type;
            start += size;
            switch (type)
            {
                case FrameType.Stdout:
                    if (Native.WriteAll(1, payload) is not 0 and int errno)
                        return errno == Native.EPIPE
                            ? BrokenPipe
                            : Fail(name, $"write error: {Native.ErrnoText(errno)}", 1);
                    break;
                case FrameType.Stderr:
                    Native.WriteAll(2, payload); // if it is closed, nobody wants to know
                    break;
                case FrameType.StdinTaken:
                    int count = (int)Frames.ReadUInt(payload);
                    if (inputWanted is null)
                        inputWanted = StartInput(host, count);
                    else
                        inputWanted.Release(count);
                    break;
                case FrameType.Exited:
                    return Exited.Decode(payload).ExitCode;
                default:
                    throw new InvalidDataException($"unexpected frame type {type} from the host");
            }
        }
    }

    /// <summary>With its header, or 0 if the frame isn't complete yet.</summary>
    private static int FrameSize(ReadOnlySpan<byte> received)
    {
        if (received.Length < Frames.HeaderSize)
            return 0;
        uint length = Frames.ReadHeader(received).Length; // of the type and the payload
        if (length is 0 or > 1 + AgentProtocol.MaxChunk)
            throw new InvalidDataException($"unexpected frame of {length} bytes from the host");
        int size = Frames.HeaderSize - 1 + (int)length;
        return received.Length < size ? 0 : size;
    }

    /// <summary>The host wants standard input. Returns what to release for each further chunk that it wants.</summary>
    private static SemaphoreSlim StartInput(int host, int count)
    {
        SemaphoreSlim wanted = new(count);
        // In the background, so it doesn't hold up the exit while it waits for input.
        new Thread(() => CopyInput(host, wanted), 256 * 1024) { IsBackground = true }.Start();
        return wanted;
    }

    /// <summary>Reads a chunk only once the host wants one. The only writer to the host by then.</summary>
    private static void CopyInput(int host, SemaphoreSlim wanted)
    {
        byte[] frame = new byte[Frames.DataOffset + AgentProtocol.OutputChunk];
        while (true)
        {
            wanted.Wait();
            int n = Native.Read(0, frame.AsSpan(Frames.DataOffset));
            ReadOnlyMemory<byte> next =
                n > 0
                    ? Frames.DataInPlace(FrameType.Stdin, frame, n)
                    : Frames.Empty(FrameType.CloseStdin); // also after an error, such as a closed stdin
            if (Native.WriteAll(host, next.Span) != 0 || n <= 0)
                return; // if the host is gone, the other thread sees that too
        }
    }

    /// <summary>"" if it was deleted.</summary>
    private static string WorkingDirectory()
    {
        try
        {
            return Environment.CurrentDirectory;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static int Fail(string name, string message, int exitCode = Failed)
    {
        Native.WriteAll(2, Encoding.UTF8.GetBytes($"{name}: {message}\n"));
        return exitCode;
    }
}
