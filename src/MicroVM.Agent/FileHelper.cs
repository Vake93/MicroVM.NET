using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace MicroVM.Agent;

/// <summary>
/// File mode: a child of the agent that copies one file of the image to its standard output, or its standard input to
/// the file. In a process of its own, because a slow disk or share must not hold up the agent's few threads. It works as
/// root, inside the image. The exit code tells the host the kind of failure; standard error says why.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class FileHelper
{
    /// <summary>/init --read-file &lt;path&gt;</summary>
    public const string ReadFlag = "--read-file";

    /// <summary>/init --write-file &lt;path&gt; &lt;owner&gt; &lt;mode&gt;, both "" if not given</summary>
    public const string WriteFlag = "--write-file";

    private const int BufferSize = 256 * 1024;

    public static string[] Arguments(string path) => [ReadFlag, path];

    public static string[] Arguments(WriteFile file) =>
        [WriteFlag, file.Path, file.Owner, file.Mode?.ToString(CultureInfo.InvariantCulture) ?? ""];

    public static int Run(string[] args)
    {
        try
        {
            Native.setsid(); // a group of its own, as the agent expects of what it starts
            if (Launcher.EnterRoot() is { } failure)
                throw new IOException(failure);
            if (Directory.Exists(args[1]))
                throw new IOException("It is a directory.");
            if (args[0] == ReadFlag)
                Read(args[1]);
            else
                Write(
                    args[1],
                    args[2],
                    args[3].Length == 0 ? null : uint.Parse(args[3], CultureInfo.InvariantCulture)
                );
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

    private static void Read(string path)
    {
        using FileStream file = new(
            path,
            new FileStreamOptions
            {
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete, // no lock
                BufferSize = 0,
            }
        );
        using FileStream output = StandardStream(1, FileAccess.Write);
        // With a size: without one, a file of length 0, as those in /proc are, would be copied byte by byte.
        file.CopyTo(output, BufferSize);
    }

    private static void Write(string path, string owner, uint? mode)
    {
        // Before the file is touched.
        ResolvedUser? user = owner.Length == 0 ? null : Launcher.ResolveUser(owner);
        if (Path.GetDirectoryName(path) is { Length: > 0 } parent)
            Directory.CreateDirectory(parent);
        using FileStream file = new(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 0,
                UnixCreateMode = (UnixFileMode)(mode ?? DefaultMode),
            }
        );
        // Before the content, so a secret is never readable to others.
        if (
            user is not null
            && Native.fchown((int)file.SafeFileHandle.DangerousGetHandle(), user.Uid, user.Gid) != 0
        )
            throw new IOException($"Could not set the owner: {Native.ErrnoText(Native.Errno)}.");
        if (mode is { } m) // also for a file that existed, and whatever the umask
            File.SetUnixFileMode(file.SafeFileHandle, (UnixFileMode)m);
        using FileStream input = StandardStream(0, FileAccess.Read);
        input.CopyTo(file, BufferSize);
    }

    private const uint DefaultMode = 0x1A4; // 0644, rw-r--r--

    private static FileStream StandardStream(int fd, FileAccess access) =>
        new(new SafeFileHandle(fd, ownsHandle: false), access, bufferSize: 0);

    private static int Fail(int code, string message)
    {
        try
        {
            Console.Error.Write(message);
        }
        catch (IOException) { }
        return code;
    }
}
