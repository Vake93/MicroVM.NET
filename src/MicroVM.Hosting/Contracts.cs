using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MicroVM.Agent;

namespace MicroVM.Hosting;

/// <summary>What this host can do. Mapped to the public HostCapabilities. NestedVirtualizationReason says why nested virtualization is off, and how to fix it.</summary>
internal sealed record HostCheck(
    bool CanRun,
    string? Reason,
    bool NestedVirtualization = false,
    string? NestedVirtualizationReason = null
);

/// <summary>Everything needed to boot one VM. Nothing VMM-specific.</summary>
internal sealed record VmSpec
{
    public required string KernelPath { get; init; }
    public required string InitrdPath { get; init; }
    public required string KernelCmdline { get; init; }

    /// <summary>The image as a file system, attached read-only as virtio-blk with serial <see cref="AgentProtocol.RootDiskSerial"/>.</summary>
    public string? RootDiskPath { get; init; }

    /// <summary>
    /// An ext4 file system for what the guest writes, attached with serial <see cref="AgentProtocol.TempDiskSerial"/>.
    /// null = its memory.
    /// </summary>
    public string? TempDiskPath { get; init; }

    public int Cpus { get; init; } = 1;
    public int MemoryMb { get; init; } = 512;

    /// <summary>Expose VT-x/AMD-V to the guest.</summary>
    public bool NestedVirtualization { get; init; }

    /// <summary>null = no network device.</summary>
    public VmNetwork? Network { get; init; }

    /// <summary>One virtio-fs device each.</summary>
    public IReadOnlyList<VmShare> Shares { get; init; } = [];

    /// <summary>A short label for logs.</summary>
    public string LogId { get; init; } = "vm";
}

internal interface IVmBackend
{
    /// <summary>
    /// Create a VM, paused. If this throws, nothing is left behind. The VMM starts while <paramref name="spec"/> is still
    /// being prepared; <paramref name="tempDiskPath"/> is the one in it, which the VMM needs from the start.
    /// </summary>
    Task<IVmInstance> CreateAsync(Task<VmSpec> spec, string? tempDiskPath, CancellationToken ct);
}

internal interface IVmInstance : IAsyncDisposable
{
    Task StartAsync(CancellationToken ct);
    Task<Stream> ConnectVsockAsync(uint port, CancellationToken ct);

    /// <summary>
    /// The guest's first connection to a vsock port on the host. The port is open when this returns, so call it before
    /// <see cref="StartAsync"/>.
    /// </summary>
    Task<Stream> AcceptVsockAsync(uint port, CancellationToken ct);

    /// <summary>
    /// Allocate an address in the guest subnet whose traffic the NAT sends to <paramref name="hostAddress"/> on the
    /// host. Call after <see cref="StartAsync"/>; completes once the guest's network device is running.
    /// </summary>
    Task<IPAddress> MapHostAddressAsync(IPAddress hostAddress, CancellationToken ct);

    /// <summary>Completes when the guest halts or the VMM process exits.</summary>
    Task Halted { get; }

    /// <summary>After disposal: the VMM process is gone. False if it could not be stopped.</summary>
    bool Ended { get; }

    /// <summary>The last 64 KiB of console output.</summary>
    string ReadConsoleTail();

    /// <summary>The VMM's own log (stdout, stderr and the backend's notes), last 64 KiB. For diagnostics.</summary>
    string ReadVmmLog();

    /// <summary>Raised for each chunk of console output. Used by the VM tests.</summary>
    event Action<ReadOnlyMemory<byte>>? ConsoleOutput;

    /// <summary>Type into the guest console.</summary>
    Task WriteConsoleAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
}

/// <summary>Everything that differs between host operating systems. See SPEC section 6.</summary>
internal interface IHostPlatform
{
    HostCheck CheckHost();

    /// <summary>The runtime package for this host: win-x64, linux-x64, linux-arm64 or osx-arm64.</summary>
    string RuntimeId { get; }

    /// <summary>The name of the openvmm program.</summary>
    string OpenVmmFileName { get; }

    /// <summary>The physical memory of this machine.</summary>
    long TotalMemoryBytes { get; }

    /// <summary>
    /// Creates a folder in the user's profile if it is missing, and closes it to other users, also if it was there.
    /// </summary>
    void CreateUserDirectory(string path);

    /// <summary>Creates a directory only the current user can access, with a short path. The caller deletes it.</summary>
    string CreatePrivateDirectory();

    /// <summary>
    /// Creates a file of <paramref name="size"/> zeros that takes up space only where it is written, and that only
    /// the current user can open. It is deleted once this process and openvmm have closed it, however they end.
    /// </summary>
    HostTempFile CreateTempFile(string directory, long size);

    /// <summary>
    /// Starts a process that dies when this process dies, however it ends. It can open <paramref name="tempFilePath"/>,
    /// the <see cref="HostTempFile.Path"/> of a temporary file of this platform; other temporary files aren't handed
    /// to it.
    /// </summary>
    Process StartContained(ProcessStartInfo startInfo, string? tempFilePath);

    /// <summary>OpenVMM's mount options for one share on this host.</summary>
    string GetShareMountOptions(string hostPath, bool readOnly);

    /// <summary>
    /// The full path of a folder to share. Throws <see cref="ArgumentException"/> with a clear message if it does
    /// not exist, is not a directory, or is a kind of path v1 doesn't share (network or device paths).
    /// </summary>
    string ResolveShareRoot(string hostPath);

    /// <summary>How to spell a resolved share root for OpenVMM on this host.</summary>
    string GetShareRootForVmm(string hostPath);

    /// <summary>A TCP socket that can bind an address exactly when openvmm's own sockets can.</summary>
    Socket CreateTcpSocket(AddressFamily family);

    /// <summary>
    /// Why a host port can't be bound, to follow its name in a message ("is already in use"). null for an error that
    /// means nothing special on this host.
    /// </summary>
    string? DescribePortError(SocketError error);

    /// <summary>
    /// This app's console in raw mode, for a terminal in the guest: keys arrive as bytes (Ctrl+C too) and output
    /// understands VT sequences. null when standard input or output isn't a console. Disposing restores it.
    /// </summary>
    IHostConsole? OpenRawConsole();

    /// <summary>
    /// Standard input as it is (a pipe, a file or a console), read with a timeout. A blocking read on it can't be
    /// cancelled, and one left pending after a session would take input meant for the app.
    /// </summary>
    IHostInput OpenStandardInput();
}

/// <param name="Path">Where openvmm can open it, for as long as <paramref name="Stream"/> is open.</param>
internal sealed record HostTempFile(FileStream Stream, string Path);

internal interface IHostInput : IDisposable
{
    /// <summary>The bytes read; 0 when nothing arrived within <paramref name="timeoutMs"/>; -1 at the end of input.</summary>
    int Read(Span<byte> buffer, int timeoutMs);
}

/// <summary>Its input is raw: UTF-8 and VT sequences, Ctrl+C as a byte.</summary>
internal interface IHostConsole : IHostInput
{
    /// <summary>The visible window, in character cells.</summary>
    (int Columns, int Rows) Size { get; }
}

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
