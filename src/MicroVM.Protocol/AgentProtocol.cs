namespace MicroVM.Agent;

internal static class AgentProtocol
{
    /// <summary>
    /// Bump on any incompatible change to the frames, or to what the host expects of the agent at boot. Each side
    /// rejects a mismatch.
    /// </summary>
    public const uint Version = 12;

    /// <summary>On the kernel command line when the VM has a disk for what the guest writes.</summary>
    public const string TempDiskArgument = "microvm.tempdisk";

    /// <summary>On the kernel command line for a shell on the serial console instead of the agent (MicroVM.Debug).</summary>
    public const string ShellArgument = "microvm.shell";

    /// <summary>The virtio-blk serial of the image disk, by which the agent finds it.</summary>
    public const string RootDiskSerial = "microvm-rootfs";

    /// <summary>The virtio-blk serial of the disk for what the guest writes.</summary>
    public const string TempDiskSerial = "microvm-temp";

    /// <summary>
    /// How the helper that copies a guest file ends when the file doesn't exist, or may not be used: a shell's exit
    /// codes. Any other but 0 is another failure.
    /// </summary>
    public const int FileNotFound = 127,
        FileNotPermitted = 126;

    /// <summary>The agent listens here.</summary>
    public const uint VsockPort = 1024;

    /// <summary>The host listens here for the agent, which connects once it is up. Configure goes over that connection.</summary>
    public const uint HostVsockPort = 1025;

    /// <summary>
    /// The agent also listens here if the VM has host commands. The host keeps a few connections open, and the agent hands
    /// each one over to a host command that a guest program runs.
    /// </summary>
    public const uint HostCommandVsockPort = 1026;

    /// <summary>In the image: <see cref="HostCommandPath"/>, and the socket that gives a host command its connection.</summary>
    public const string HostCommandFolder = "/run/host";

    /// <summary>In the image: one program for each host command. First on the PATH of what the host starts.</summary>
    public const string HostCommandPath = HostCommandFolder + "/bin";

    /// <summary>For a command whose environment has no PATH.</summary>
    public const string DefaultPath =
        "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>Largest stdin/stdout/stderr chunk in one frame.</summary>
    public const int MaxChunk = 64 * 1024;

    /// <summary>
    /// The most input or output that both sides put in one frame. With its header a frame must fit in one vsock packet, at
    /// most 64 KiB, or a few bytes of each full one travel in a packet of their own.
    /// </summary>
    public const int OutputChunk = 60 * 1024;

    /// <summary>
    /// Stdin frames the host may send before the agent reports them written (StdinTaken). It bounds what the agent
    /// holds for a process or server that doesn't read, so the agent can keep reading the frames behind them, such as
    /// Signal, and sees when the host closes the connection.
    /// </summary>
    public const int StdinWindow = 16;

    /// <summary>Largest frame payload, after the length and type.</summary>
    public const int MaxPayload = 1024 * 1024;
}

/// <summary>A call that the other side refused or that failed there; the message says why.</summary>
internal sealed class AgentException(string message) : Exception(message);
