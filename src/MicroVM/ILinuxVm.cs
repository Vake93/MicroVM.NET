using System.Net.Sockets;

namespace MicroVM;

/// <summary>
/// How a command runs. What is not set comes from the VM's options, then from the image. The same options can be used for
/// any number of commands.
/// </summary>
public sealed record ExecOptions
{
    public IDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>();
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }

    /// <summary>
    /// Runs the process under a pseudo-terminal of this size, like <c>docker exec -t</c>: programs see a terminal,
    /// so shells prompt, editors draw and Ctrl+C (byte 0x03 on standard input) interrupts. The terminal's output,
    /// both streams, comes on <see cref="IVmProcess.StandardOutput"/>; <see cref="IVmProcess.StandardError"/> stays
    /// empty. Closing standard input sends Ctrl+D. TERM is xterm-256color unless the environment sets it.
    /// </summary>
    public TerminalSize? Terminal { get; init; }
}

/// <summary>A terminal's size in character cells, each from 1 to 65535.</summary>
public readonly record struct TerminalSize(int Columns, int Rows);

/// <summary>For <c>WriteFileAsync</c>. What is null stays as it is on a file that exists.</summary>
public sealed record GuestFileOptions
{
    /// <summary>
    /// The file's owner, in the forms of <see cref="ExecOptions.User"/>: <c>name</c>, <c>uid</c>, <c>name:group</c> or
    /// <c>uid:gid</c>. null = root for a new file.
    /// </summary>
    public string? Owner { get; init; }

    /// <summary>null = 644 for a new file. For a script, add the execute bits.</summary>
    public UnixFileMode? Mode { get; init; }
}

public sealed record ExecResult(int ExitCode, string StandardOutput, string StandardError);

public enum VmState
{
    Running,
    Stopped,
    Crashed,
}

/// <summary>
/// A running VM, from <c>LinuxVm.StartAsync</c>. Code that takes this interface can be tested without a VM. Later
/// versions may add members to it.
/// </summary>
public interface ILinuxVm : IAsyncDisposable
{
    VmState State { get; }
    IReadOnlyList<PortForward> Ports { get; }

    /// <summary>The image's own process. null when <see cref="LinuxVmOptions.StartMainProcess"/> was false.</summary>
    IVmProcess? MainProcess { get; }

    /// <summary>Runs a command to its end, with no input. Any exit code is a result, not an exception.</summary>
    /// <exception cref="ProcessStartException">The command could not be started.</exception>
    Task<ExecResult> ExecAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Starts a command, and returns once it runs.</summary>
    /// <exception cref="ProcessStartException">The command could not be started.</exception>
    Task<IVmProcess> StartProcessAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs a command connected to this app's console, like <c>docker exec -it</c>: the guest gets a terminal the
    /// size of the console window and follows its resizes, and every key, Ctrl+C included, goes to the guest.
    /// Returns the exit code once the command exits. When the console is redirected, standard input, output and
    /// error are piped instead, with a terminal only if <see cref="ExecOptions.Terminal"/> is set.
    /// </summary>
    /// <exception cref="ProcessStartException">The command could not be started.</exception>
    Task<int> RunInteractiveAsync(
        IReadOnlyList<string> command,
        ExecOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Connects to a TCP server in the guest, on its <c>127.0.0.1</c> or, if nothing listens there, its <c>::1</c>. It
    /// needs no forwarded port and no network device, and reaches servers that listen only on the guest's loopback.
    /// </summary>
    /// <exception cref="SocketException">
    /// The connection failed, with <see cref="SocketError.ConnectionRefused"/> when nothing listens on the port yet.
    /// </exception>
    Task<VmConnection> ConnectAsync(int guestPort, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a file in the guest, as root, up to 64 MiB. It works in images without a shell. Symlinks are followed. The
    /// overload with <c>maxBytes</c> sets another limit.
    /// </summary>
    /// <param name="guestPath">An absolute path, also one in a share.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="FileNotFoundException">The file doesn't exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The guest may not read the file.</exception>
    /// <exception cref="LinuxVmException">The file is too large, or can't be read for another reason.</exception>
    Task<byte[]> ReadFileAsync(string guestPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same for a file of any size, into <paramref name="destination"/>. After a failure, it can hold a part of the
    /// file. There is no limit, and a guest can send data without end: cancel the call, or let the stream throw, to stop it.
    /// </summary>
    /// <inheritdoc cref="ReadFileAsync(string, CancellationToken)"/>
    Task ReadFileAsync(
        string guestPath,
        Stream destination,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes a file in the guest, as root, and creates missing folders. A file that exists is overwritten in place, and
    /// keeps its owner and mode unless <paramref name="options"/> sets them. Symlinks are followed. After a failure or a
    /// cancellation, the file can hold a part of the content.
    /// </summary>
    /// <param name="guestPath">An absolute path, also one in a share.</param>
    /// <param name="content">All of the file's content.</param>
    /// <param name="options">null = a new file is root's, with mode 644.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="UnauthorizedAccessException">The guest may not write the file.</exception>
    /// <exception cref="LinuxVmException">The file can't be written for another reason.</exception>
    Task WriteFileAsync(
        string guestPath,
        ReadOnlyMemory<byte> content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>The same for content of any size: a stream, read from its current position to its end.</summary>
    /// <inheritdoc cref="WriteFileAsync(string, ReadOnlyMemory{byte}, GuestFileOptions?, CancellationToken)"/>
    Task WriteFileAsync(
        string guestPath,
        Stream content,
        GuestFileOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Sends SIGTERM to every process in the guest, waits up to <paramref name="gracePeriod"/> (null = 10 seconds), kills
    /// what is left and powers off. Disposing the VM does the same with 2 seconds.
    /// </summary>
    Task StopAsync(TimeSpan? gracePeriod = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// A process in the guest. Read StandardOutput and StandardError at the same time: each holds up to 1 MiB unread, and
/// once one is full the process waits, on both. The main process never waits: what doesn't fit is discarded. Disposing it
/// kills the process if it still runs.
/// </summary>
public interface IVmProcess : IAsyncDisposable
{
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }

    /// <summary>Sends a Linux signal, such as 15 for SIGTERM, to the process and its group.</summary>
    Task SignalAsync(int signal, CancellationToken cancellationToken = default);

    /// <summary>Resizes the process's terminal; it gets SIGWINCH. Only for a process started with a terminal.</summary>
    Task ResizeTerminalAsync(TerminalSize size, CancellationToken cancellationToken = default);

    /// <summary>Returns the exit code: 128 + n for a process that signal n killed.</summary>
    Task<int> WaitForExitAsync(CancellationToken cancellationToken = default);
}
