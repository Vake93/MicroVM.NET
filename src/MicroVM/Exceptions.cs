namespace MicroVM;

/// <summary>Messages can quote the guest, an image or a registry, so they go through <see cref="GuestText.Clean"/>.</summary>
public class LinuxVmException(string message, Exception? inner = null)
    : Exception(GuestText.Clean(message), inner);

/// <summary>Hypervisor missing, disabled or not permitted. The message says how to fix it.</summary>
public sealed class HostNotSupportedException(string message) : LinuxVmException(message);

public sealed class ImageException(string message, Exception? inner = null)
    : LinuxVmException(message, inner);

/// <summary>
/// A command could not be started, such as one that doesn't exist. The message says why. Once a command runs, its exit
/// code is a result, whatever it is.
/// </summary>
public sealed class ProcessStartException(string message, int exitCode) : LinuxVmException(message)
{
    /// <summary>
    /// What a shell or <c>docker run</c> would exit with: 127 if the command or its interpreter doesn't exist, 126 if it
    /// can't be executed, 125 if its user, working directory or terminal could not be set up.
    /// </summary>
    public int ExitCode { get; } = exitCode;
}

/// <summary>The VM didn't start or stopped unexpectedly. Carries the last console output.</summary>
public sealed class VmFailedException(string message, string consoleTail)
    : LinuxVmException(message)
{
    /// <summary>The guest's own text, unchanged. To print or log it, use <see cref="CleanConsoleTail"/>.</summary>
    public string ConsoleTail { get; } = consoleTail;

    /// <summary><see cref="ConsoleTail"/> without escape sequences and control characters.</summary>
    public string CleanConsoleTail => GuestText.Clean(ConsoleTail);
}
