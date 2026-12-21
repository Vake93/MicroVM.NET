namespace MicroVM.Hosting;

/// <summary>The VMM failed or the VM stopped unexpectedly. Mapped to the public VmFailedException.</summary>
internal sealed class VmBackendException(
    string message,
    string consoleTail,
    Exception? inner = null
) : Exception(message, inner)
{
    public string ConsoleTail { get; } = consoleTail;
}
