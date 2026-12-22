namespace MicroVM.VmTests.Hosts;

/// <summary>
/// What the VM tests do or see differently on each host OS. A test asks the driver for the host-specific step or fact
/// and makes the common assertions itself; a check that exists on one host only is a driver method named Assert....
/// </summary>
internal interface IHostDriver
{
    /// <summary>The file name of an executable built from <paramref name="name"/>: Run.exe on Windows, Run on Linux.</summary>
    string ExecutableName(string name);

    /// <summary>The ids of the direct children of a process.</summary>
    IReadOnlyList<int> ChildProcessIds(int parent);

    /// <summary>
    /// Starts a console app the way a user's terminal runs it, so that <see cref="SendCtrlCAsync"/> reaches it as
    /// Ctrl+C does.
    /// </summary>
    Task<Process> StartConsoleAppAsync(string exe, CancellationToken ct, params string[] args);

    /// <summary>Presses Ctrl+C on an app from <see cref="StartConsoleAppAsync"/>.</summary>
    Task SendCtrlCAsync(Process app, CancellationToken ct);

    /// <summary>The exit code of an app from <see cref="StartConsoleAppAsync"/>, once it has exited.</summary>
    int ExitCodeOf(Process app);

    /// <summary>The file system of the volume that holds a path, as the OS names it: NTFS, exFAT, ext4, exfat...</summary>
    string FileSystemOf(string path);

    /// <summary>How guest chmod and chown behave on a share on this host.</summary>
    /// <param name="volumeKeepsLinuxMetadata">The shared folder is on NTFS or a Linux file system, not FAT32 or exFAT.</param>
    ShareBehaviour ShareBehaviour(bool volumeKeepsLinuxMetadata);

    /// <summary>
    /// Asserts that openvmm was not let through the host firewall, as answering a firewall prompt would do. Only
    /// Windows prompts; elsewhere there is nothing to check.
    /// </summary>
    Task AssertOpenVmmHasNoFirewallRuleAsync(CancellationToken ct);
}

/// <summary>
/// How guest chmod and chown behave on a share (SPEC section 10), for one host and kind of volume. Owners are
/// "uid:gid".
/// </summary>
/// <param name="KeepsModes">chmod changes the mode. When false it still succeeds, but every file keeps <paramref name="FixedMode"/>.</param>
/// <param name="FixedMode">The mode of every file when <paramref name="KeepsModes"/> is false.</param>
/// <param name="NewFileOwner">The owner of a file the guest creates (as root).</param>
/// <param name="AllowedOwner">An owner chown succeeds with.</param>
/// <param name="OwnerAfterChown">The owner the guest sees after chown to <paramref name="AllowedOwner"/>.</param>
/// <param name="ForbiddenOwner">An owner chown must refuse with EPERM, or null when the host refuses none.</param>
internal sealed record ShareBehaviour(
    bool KeepsModes,
    string FixedMode,
    string NewFileOwner,
    string AllowedOwner,
    string OwnerAfterChown,
    string? ForbiddenOwner
)
{
    public string ModeAfterChmod(string requested) => KeepsModes ? requested : FixedMode;
}
