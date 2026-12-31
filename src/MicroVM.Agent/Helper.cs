using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;

namespace MicroVM.Agent;

/// <summary>
/// This binary once more, as a child of the agent that becomes a command or copies files. It waits for its task on its
/// standard input, so it can be started before there is one: starting .NET takes longer than most of what follows. A
/// task is a frame in that pipe because every guest user can read a command line, and an environment often holds secrets.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class Helper : IDisposable
{
    /// <summary>/init --helper &lt;start pipe&gt;</summary>
    public const string Flag = "--helper";

    private Helper(Process process, StartPipe startPipe)
    {
        Process = process;
        StartPipe = startPipe;
    }

    public Process Process { get; }

    /// <summary>Says when a command runs, or why it can't. Files don't need it.</summary>
    public StartPipe StartPipe { get; }

    /// <summary>Its standard input: a task, then the command's input or the frames with a file's content.</summary>
    public Stream Input => Process.StandardInput.BaseStream;

    /// <exception cref="InvalidOperationException">The guest can't create a process.</exception>
    public static Helper Start()
    {
        StartPipe pipe = StartPipe.Create();
        try
        {
            Process process = Process.Start(StartInfo(pipe.Path))
                ?? throw new InvalidOperationException("Process.Start returned null.");
            return new Helper(process, pipe);
        }
        catch (Exception e)
        {
            pipe.Dispose();
            if (e is Win32Exception)
                throw new InvalidOperationException(e.Message, e);
            throw;
        }
    }

    /// <summary>In the helper: waits for the task and does it. A command that starts never returns.</summary>
    public static int Run(string startPipe)
    {
        // First, and before chroot: the path is the agent's.
        int pipe = StartPipe.Open(startPipe);
        if (pipe < 0)
        {
            Console.Error.Write($"open {startPipe}: {Native.ErrnoText(Native.Errno)}"); // which the agent reports
            return 125;
        }
        if (ReadTask() is not { } task)
            return 0; // the agent is gone
        if (task.Type != FrameType.Exec)
            return FileHelper.Run(task);
        Native.SetProcessName("launcher"); // for ps, until the command replaces it
        return Launcher.Run(Frames.ReadString(task.Payload), pipe);
    }

    /// <summary>Only that frame: what follows it is the command's input. null once the agent closes the pipe.</summary>
    public static Frame? ReadTask()
    {
        if (ReadHeader() is not { } header)
            return null;
        byte[] payload = new byte[header.Length];
        return ReadWhole(payload) ? new Frame(header.Type, payload) : null;
    }

    /// <summary>A frame's type, and the length of the payload that follows.</summary>
    public static (int Length, FrameType Type)? ReadHeader()
    {
        Span<byte> bytes = stackalloc byte[Frames.HeaderSize];
        if (!ReadWhole(bytes))
            return null;
        (uint length, FrameType type) = Frames.ReadHeader(bytes);
        return ((int)length - 1, type);
    }

    /// <summary>On Linux, Process's streams are pipes, which give their fd.</summary>
    public static int PipeFd(Stream processStream) =>
        (int)((PipeStream)processStream).SafePipeHandle.DangerousGetHandle();

    /// <summary>If the helper was killed while it waited, this does nothing: its exit tells the caller.</summary>
    public async Task GiveAsync(ReadOnlyMemory<byte> task, CancellationToken ct)
    {
        try
        {
            await Input.WriteAsync(task, ct).ConfigureAwait(false);
        }
        catch (IOException) { }
    }

    public void EnlargePipes()
    {
        foreach (Stream s in (Stream[])[Input, Process.StandardOutput.BaseStream])
            Native.EnlargePipe(PipeFd(s));
    }

    /// <summary>Unless it has already exited.</summary>
    public void Kill()
    {
        if (!Process.HasExited)
            _ = Native.kill(Process.Id, Native.SIGKILL);
    }

    public void Dispose()
    {
        StartPipe.Dispose();
        // Process.Dispose leaves these open, and a child still writing would then hang instead of getting an error.
        Input.Dispose();
        Process.StandardOutput.Dispose();
        Process.StandardError.Dispose();
        Process.Dispose();
    }

    private static ProcessStartInfo StartInfo(string startPipe)
    {
        ProcessStartInfo psi = new("/init")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
            ArgumentList = { Flag, startPipe },
        };
        psi.Environment.Clear(); // nothing of ours, and nothing of the target's, reaches the helper's runtime
        // A faster start for it: no reading of CPU cache sizes, and no thread for the GC. The target doesn't get these.
        psi.Environment["DOTNET_GCgen0size"] = "400000"; // hexadecimal: 4 MB
        psi.Environment["DOTNET_gcConcurrent"] = "0";
        return psi;
    }

    private static bool ReadWhole(Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            int n = Native.Read(0, buffer);
            if (n <= 0)
                return false;
            buffer = buffer[n..];
        }
        return true;
    }
}

/// <summary>Helpers that wait for a task.</summary>
[SupportedOSPlatform("linux")]
internal sealed class HelperPool
{
    /// <summary>One for the next command, and one for a command that follows before the first is replaced.</summary>
    private const int Size = 2;

    // Held while a helper starts: waiting for that one is faster than starting another.
    private readonly Lock _gate = new();
    private readonly Stack<Helper> _new = [];
    private readonly Stack<Helper> _forFiles = []; // have copied one, so they are inside the image and can't start a command
    private bool _stopped;

    /// <exception cref="InvalidOperationException">None was waiting, and the guest can't create a process.</exception>
    public Helper Take()
    {
        lock (_gate)
        {
            if (TakeFrom(_new) is { } helper)
                return helper;
        }
        return Helper.Start();
    }

    /// <summary>For files: <see cref="Return"/> it afterwards if it can copy another one.</summary>
    /// <exception cref="InvalidOperationException">None was waiting, and the guest can't create a process.</exception>
    public Helper TakeForFiles()
    {
        lock (_gate)
        {
            if (TakeFrom(_forFiles) is { } helper)
                return helper;
        }
        return Take();
    }

    public void Return(Helper helper)
    {
        lock (_gate)
        {
            if (!_stopped && _forFiles.Count < Size)
            {
                _forFiles.Push(helper);
                return;
            }
        }
        helper.Dispose(); // which closes its input, so it exits
    }

    /// <summary>Starts what is missing. Best effort: without them, commands only start more slowly.</summary>
    public void Refill()
    {
        try
        {
            while (AddOne()) { }
        }
        catch (Exception e) when (e is InvalidOperationException or AgentException) { }
    }

    /// <summary>Ends those that wait, so a shutdown doesn't have to wait for them.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            foreach (Helper helper in (Helper[])[.. _new, .. _forFiles])
            {
                helper.Kill();
                helper.Dispose();
            }
            _new.Clear();
            _forFiles.Clear();
        }
    }

    private static Helper? TakeFrom(Stack<Helper> waiting)
    {
        while (waiting.TryPop(out Helper? helper))
        {
            if (!helper.Process.HasExited)
                return helper;
            helper.Dispose(); // something in the guest killed it
        }
        return null;
    }

    private bool AddOne()
    {
        lock (_gate)
        {
            if (_stopped || _new.Count >= Size)
                return false;
            _new.Push(Helper.Start());
            return true;
        }
    }
}
