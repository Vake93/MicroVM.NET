namespace MicroVM.Agent;

/// <summary>Constants both sides agree on.</summary>
internal static class AgentProtocol
{
    /// <summary>Bump on any incompatible change to the frames. Each side rejects a mismatch.</summary>
    public const uint Version = 5;

    /// <summary>The agent listens here.</summary>
    public const uint VsockPort = 1024;

    /// <summary>Largest stdin/stdout/stderr chunk in one frame.</summary>
    public const int MaxChunk = 64 * 1024;

    /// <summary>Largest frame payload, after the length and type.</summary>
    public const int MaxPayload = 1024 * 1024;
}

/// <summary>A call that the other side refused or that failed there; the message says why.</summary>
internal sealed class AgentException(string message) : Exception(message);
