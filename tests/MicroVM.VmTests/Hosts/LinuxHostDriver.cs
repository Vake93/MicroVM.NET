using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.VmTests.Hosts;

[SupportedOSPlatform("linux")]
internal sealed class LinuxHostDriver : IHostDriver
{
    public string ExecutableName(string name) => name;

    /// <summary>
    /// From /proc/&lt;pid&gt;/stat: "pid (comm) state ppid ...". comm may hold spaces and parentheses, so the fields
    /// are read after the last ')'.
    /// </summary>
    public IReadOnlyList<int> ChildProcessIds(int parent)
    {
        List<int> result = [];
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out int pid))
                continue;
            string stat;
            try
            {
                stat = File.ReadAllText(Path.Combine(dir, "stat"));
            }
            catch (IOException)
            {
                continue; // the process ended
            }
            string[] fields = stat[(stat.LastIndexOf(')') + 1)..]
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 1 && int.TryParse(fields[1], out int ppid) && ppid == parent)
                result.Add(pid);
        }
        return result;
    }

    /// <summary>
    /// In its own session and process group, as a terminal runs a foreground job. setsid execs the app in place, so
    /// the returned process is the app itself and its exit code can be read.
    /// </summary>
    public Task<Process> StartConsoleAppAsync(
        string exe,
        CancellationToken ct,
        params string[] args
    )
    {
        ProcessStartInfo psi = new("setsid")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(exe);
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        Process app = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {exe}.");
        // The apps log to a file; drain the pipes so a full one never blocks them.
        app.BeginOutputReadLine();
        app.BeginErrorReadLine();
        return Task.FromResult(app);
    }

    /// <summary>SIGINT to the app's process group, as a terminal sends for Ctrl+C.</summary>
    public Task SendCtrlCAsync(Process app, CancellationToken ct)
    {
        const int sigint = 2;
        if (kill(-app.Id, sigint) != 0)
            throw new InvalidOperationException(
                $"kill(-{app.Id}, SIGINT) failed: errno {Marshal.GetLastPInvokeError()}"
            );
        return Task.CompletedTask;
    }

    public int ExitCodeOf(Process app) => app.ExitCode;

    /// <summary>The file system of the longest mount point above the path.</summary>
    public string FileSystemOf(string path)
    {
        string full = Path.GetFullPath(path);
        DriveInfo volume = DriveInfo
            .GetDrives()
            .Where(d =>
                full == d.Name
                || full.StartsWith(
                    d.Name.EndsWith('/') ? d.Name : d.Name + "/",
                    StringComparison.Ordinal
                )
            )
            .MaxBy(d => d.Name.Length)
            ?? throw new InvalidOperationException($"No mounted volume holds {full}.");
        return volume.DriveFormat;
    }

    /// <summary>
    /// Ownership passes through to the host files (SPEC section 10): files belong to the user running the tests,
    /// and an unprivileged user can only "chown" a file to itself. FAT32/exFAT keep no modes: every file has the
    /// mount's mode (755 from build/setup-test-volume.sh) and owner (the user who mounted it).
    /// </summary>
    public ShareBehaviour ShareBehaviour(bool volumeKeepsLinuxMetadata)
    {
        (int uid, int gid) = HostIds();
        string self = $"{uid}:{gid}";
        string? other =
            uid == 0 ? null
            : uid == 1000 ? "1001:1001"
            : "1000:1000";
        return new(
            KeepsModes: volumeKeepsLinuxMetadata,
            FixedMode: volumeKeepsLinuxMetadata ? "" : "755",
            NewFileOwner: self,
            AllowedOwner: self,
            OwnerAfterChown: self,
            ForbiddenOwner: other
        );
    }

    /// <summary>Linux shows no firewall prompt, so there is nothing to check.</summary>
    public Task AssertOpenVmmHasNoFirewallRuleAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>This process's effective uid and gid, from /proc (.NET has no API for them).</summary>
    static (int Uid, int Gid) HostIds()
    {
        int uid = -1;
        int gid = -1;
        foreach (string line in File.ReadLines("/proc/self/status"))
        {
            // "Uid:\treal\teffective\tsaved\tfs"
            string[] fields = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 2 && fields[0] == "Uid:")
                uid = int.Parse(fields[2], CultureInfo.InvariantCulture);
            else if (fields.Length > 2 && fields[0] == "Gid:")
                gid = int.Parse(fields[2], CultureInfo.InvariantCulture);
        }
        Assert.True(uid >= 0 && gid >= 0, "No Uid or Gid line in /proc/self/status.");
        return (uid, gid);
    }

    [DllImport("libc", SetLastError = true)]
    static extern int kill(int pid, int sig);
}
