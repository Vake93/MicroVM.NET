using System.Diagnostics;
using System.Net.Sockets;

namespace MicroVM.Hosting;

internal static class HostPlatforms
{
    public static IHostPlatform Current =>
        OperatingSystem.IsWindows() ? new WindowsHostPlatform()
        : OperatingSystem.IsLinux() ? new LinuxHostPlatform()
        : OperatingSystem.IsMacOS() ? new MacHostPlatform()
        : new UnsupportedHostPlatform();
}

/// <summary>For operating systems that can't run VMs here (FreeBSD, for example).</summary>
internal sealed class UnsupportedHostPlatform : IHostPlatform
{
    private const string Message =
        "This operating system is not supported. VMs run on Windows 11 x64, on Linux (x64 or arm64) with KVM and on macOS with Apple silicon.";

    public string RuntimeId => throw new PlatformNotSupportedException(Message);

    public string OpenVmmFileName => throw new PlatformNotSupportedException(Message);

    public long TotalMemoryBytes => throw new PlatformNotSupportedException(Message);

    public HostCheck CheckHost() => new(false, Message);

    public void CreateUserDirectory(string path) =>
        throw new PlatformNotSupportedException(Message);

    public void CreateClosedDirectory(string path) =>
        throw new PlatformNotSupportedException(Message);

    public string CreatePrivateDirectory() => throw new PlatformNotSupportedException(Message);

    public HostTempFile CreateTempFile(string directory, long size) =>
        throw new PlatformNotSupportedException(Message);

    public Process StartContained(ProcessStartInfo startInfo, string? tempFilePath) =>
        throw new PlatformNotSupportedException(Message);

    public string GetShareMountOptions(string hostPath, bool readOnly) =>
        throw new PlatformNotSupportedException(Message);

    public string ResolveShareRoot(string hostPath) =>
        throw new PlatformNotSupportedException(Message);

    public string GetShareRootForVmm(string hostPath) =>
        throw new PlatformNotSupportedException(Message);

    // Ports are planned before the host is checked, whose message says more than an exception here would.
    public Socket CreateTcpSocket(AddressFamily family) =>
        new(family, SocketType.Stream, ProtocolType.Tcp);

    public string? DescribePortError(SocketError error) => null;

    public IHostConsole? OpenRawConsole() => null;

    public IHostInput OpenStandardInput() => throw new PlatformNotSupportedException(Message);
}
