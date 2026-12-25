namespace MicroVM.Agent;

internal static class AgentProtocol
{
    /// <summary>
    /// Bump on any incompatible change to the frames, or to what the host expects of the agent at boot. Each side
    /// rejects a mismatch.
    /// </summary>
    public const uint Version = 8;

    /// <summary>On the kernel command line when the VM has a disk for what the guest writes.</summary>
    public const string TempDiskArgument = "microvm.tempdisk";

    /// <summary>On the kernel command line for a shell on the serial console instead of the agent (MicroVM.Debug).</summary>
    public const string ShellArgument = "microvm.shell";

    /// <summary>The agent listens here.</summary>
    public const uint VsockPort = 1024;

    /// <summary>The host listens here for the agent, which connects once it is up. Configure goes over that connection.</summary>
    public const uint HostVsockPort = 1025;

    /// <summary>Largest stdin/stdout/stderr chunk in one frame.</summary>
    public const int MaxChunk = 64 * 1024;

    /// <summary>
    /// Stdin frames the host may send before the agent reports them written (StdinTaken). It bounds what the agent
    /// holds for a process that doesn't read, so the agent can keep reading the frames behind them, such as Signal.
    /// </summary>
    public const int StdinWindow = 16;

    /// <summary>Largest frame payload, after the length and type.</summary>
    public const int MaxPayload = 1024 * 1024;
}

/// <summary>A call that the other side refused or that failed there; the message says why.</summary>
internal sealed class AgentException(string message) : Exception(message);
