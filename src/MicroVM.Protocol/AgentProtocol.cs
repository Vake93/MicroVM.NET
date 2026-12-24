namespace MicroVM.Agent;

internal static class AgentProtocol
{
    /// <summary>Bump on any incompatible change to the frames. Each side rejects a mismatch.</summary>
    public const uint Version = 6;

    /// <summary>The agent listens here.</summary>
    public const uint VsockPort = 1024;

    /// <summary>The agent prints this on the console once it listens, so the host needn't wait for its next attempt.</summary>
    public const string ListeningMessage = "microvm-agent: listening on vsock";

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
