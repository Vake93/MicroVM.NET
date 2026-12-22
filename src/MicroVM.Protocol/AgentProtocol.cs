namespace MicroVM.Agent.V1;

/// <summary>Constants both sides agree on.</summary>
internal static class AgentProtocol
{
    /// <summary>Bump on any incompatible change to agent.proto. Each side rejects a mismatch.</summary>
    public const uint Version = 2;

    /// <summary>The agent listens here.</summary>
    public const uint VsockPort = 1024;

    /// <summary>Largest stdin/stdout/stderr chunk in one message.</summary>
    public const int MaxChunk = 64 * 1024;
}
