using Microsoft.Win32.SafeHandles;

namespace MicroVM.Agent;

/// <summary>
/// A <see cref="Helper"/> that copies files of the image, one after another. In a process of its own, because a slow disk
/// or share must not hold up the agent's few threads. It works as root, inside the image. It gets a ReadFile or WriteFile
/// call as the host sent it, and answers with the same frames as the agent, which only passes them on.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class FileHelper
{
    private const uint DefaultMode = 0x1A4; // 0644, rw-r--r--

    /// <summary>
    /// Ends when the agent closes the pipe, or after a failure: then some of the content may still be on its way.
    /// </summary>
    public static int Run(Frame call)
    {
        Native.setsid(); // a group of its own, as the agent expects of what it starts
        if (Launcher.EnterRoot() is { } failure)
            return Fail(125, failure);
        byte[] buffer = new byte[Frames.DataOffset + AgentProtocol.OutputChunk];
        for (Frame? next = call; next is { } file; next = Helper.ReadTask())
        {
            Native.SetProcessName(file.Type == FrameType.ReadFile ? "read-file" : "write-file");
            if (Copy(file, buffer) is not 0 and int code)
                return code;
            Native.SetProcessName("init");
            _ = Native.WriteAll(1, new Exited(0, "").Encode().Span);
        }
        return 0;
    }

    private static int Copy(Frame call, byte[] buffer)
    {
        try
        {
            if (call.Type == FrameType.ReadFile)
            {
                Read(ResolveParents(Frames.ReadString(call.Payload), create: false), buffer);
            }
            else
            {
                WriteFile write = WriteFile.Decode(call.Payload);
                Write(write with { Path = ResolveParents(write.Path, create: true) }, buffer);
            }
            return 0;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Fail(AgentProtocol.FileNotFound, "It doesn't exist.");
        }
        catch (UnauthorizedAccessException e)
        {
            return Fail(AgentProtocol.FileNotPermitted, e.Message);
        }
        catch (Exception e) when (e is IOException or ArgumentException)
        {
            return Fail(125, e.Message);
        }
    }

    private static void Read(string path, byte[] buffer)
    {
        ThrowIfDirectory(path);
        using FileStream file = new(
            path,
            new FileStreamOptions
            {
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete, // no lock
                BufferSize = 0,
            }
        );
        int n;
        while ((n = file.Read(buffer, Frames.DataOffset, AgentProtocol.OutputChunk)) > 0)
            if (Native.WriteAll(1, Frames.DataInPlace(FrameType.Stdout, buffer, n).Span) != 0)
                return; // the agent is gone
    }

    private static void Write(WriteFile call, byte[] buffer)
    {
        ThrowIfDirectory(call.Path);
        // Before the file is touched.
        ResolvedUser? user = call.Owner.Length == 0 ? null : Launcher.ResolveUser(call.Owner);
        if (Path.GetDirectoryName(call.Path) is { Length: > 0 } parent)
            Directory.CreateDirectory(parent);
        using FileStream file = new(
            call.Path,
            new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0,
                UnixCreateMode = (UnixFileMode)(call.Mode ?? DefaultMode),
            }
        );
        // Before the content, so a secret is never readable to others.
        if (
            user is not null
            && Native.fchown((int)file.SafeFileHandle.DangerousGetHandle(), user.Uid, user.Gid) != 0
        )
            throw new IOException($"Could not set the owner: {Native.ErrnoText(Native.Errno)}.");
        if (call.Mode is { } mode) // also for a file that existed, and whatever the umask
            File.SetUnixFileMode(file.SafeFileHandle, (UnixFileMode)mode);
        while (true)
        {
            (int left, FrameType type) = Helper.ReadHeader() ?? throw EndedEarly();
            if (type == FrameType.CloseStdin)
                return;
            while (left > 0)
            {
                int n = Native.Read(0, buffer.AsSpan(0, Math.Min(left, buffer.Length)));
                if (n <= 0)
                    throw EndedEarly();
                file.Write(buffer, 0, n);
                left -= n;
            }
        }

        static EndOfStreamException EndedEarly() => new("The content ended early.");
    }

    /// <summary>
    /// The path without "..", which Linux takes as the parent of what comes before it, after following its links. .NET
    /// only drops the name before it, which gives another file when that name is a link.
    /// </summary>
    /// <param name="path">Absolute.</param>
    /// <param name="create">Whether to create the folders before a "..", as mkdir -p does.</param>
    private static string ResolveParents(string path, bool create)
    {
        int end;
        while ((end = (path + "/").IndexOf("/../", StringComparison.Ordinal)) >= 0)
        {
            string before = path[..end] + "/"; // the slash: only a folder has a parent here
            string? folder = Native.RealPath(before);
            if (folder is null && create && Native.Errno == Native.ENOENT)
            {
                Directory.CreateDirectory(before);
                folder = Native.RealPath(before);
            }
            if (folder is null)
                throw Native.Errno is Native.ENOENT or Native.ENOTDIR
                    ? new DirectoryNotFoundException()
                    : new IOException($"{before}: {Native.ErrnoText(Native.Errno)}.");
            path = (Path.GetDirectoryName(folder) ?? "/").TrimEnd('/') + path[(end + 3)..];
        }
        return path.Length == 0 ? "/" : path;
    }

    private static void ThrowIfDirectory(string path)
    {
        if (Directory.Exists(path))
            throw new IOException("It is a directory.");
    }

    /// <summary>The kind of failure for the host, and why.</summary>
    private static int Fail(int code, string message)
    {
        byte[] why = Encoding.UTF8.GetBytes(message);
        ReadOnlyMemory<byte> answer = Frames.Join(
            Frames.Data(FrameType.Stderr, why.AsSpan(0, Math.Min(why.Length, 4096))),
            new Exited(code, "").Encode()
        );
        _ = Native.WriteAll(1, answer.Span);
        return code;
    }
}
