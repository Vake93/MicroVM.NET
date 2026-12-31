namespace MicroVM;

/// <summary>From <see cref="LinuxVm.GetCapabilities"/>.</summary>
public sealed record HostCapabilities
{
    internal HostCapabilities() { }

    public bool CanRun { get; internal init; }

    /// <summary>Why VMs can't run here, and how to fix it. null when they can.</summary>
    public string? Reason { get; internal init; }

    /// <summary>Whether <see cref="LinuxVmOptions.NestedVirtualization"/> works here.</summary>
    public bool NestedVirtualization { get; internal init; }
}
