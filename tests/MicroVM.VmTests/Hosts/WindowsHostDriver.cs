using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MicroVM.VmTests.Hosts;

[SupportedOSPlatform("windows")]
internal sealed class WindowsHostDriver : IHostDriver
{
    public string ExecutableName(string name) => name + ".exe";

    public IReadOnlyList<int> ChildProcessIds(int parent)
    {
        List<int> result = [];
        nint snap = CreateToolhelp32Snapshot(
            0x2 /* TH32CS_SNAPPROCESS */
            ,
            0
        );
        if (snap == -1)
            throw new InvalidOperationException("CreateToolhelp32Snapshot failed");
        try
        {
            PROCESSENTRY32W e = new() { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref e))
                return result;
            do
            {
                if (e.th32ParentProcessID == parent)
                    result.Add((int)e.th32ProcessID);
            } while (Process32NextW(snap, ref e));
        }
        finally
        {
            CloseHandle(snap);
        }
        return result;
    }

    /// <summary>In its own hidden console with Ctrl+C enabled, through the CtrlC helper (see its comments).</summary>
    public async Task<Process> StartConsoleAppAsync(
        string exe,
        CancellationToken ct,
        params string[] args
    )
    {
        string started = await Tools.RunAsync(CtrlCHelper, ct, ["start", exe, .. args]);
        Process app = Process.GetProcessById(
            int.Parse(started.Trim(), CultureInfo.InvariantCulture)
        );
        _ = app.SafeHandle; // open the handle now: once the process has exited it can no longer be opened to read the exit code
        return app;
    }

    /// <summary>A CTRL_C_EVENT on the app's console, from the CtrlC helper (sending from here would hit our own console).</summary>
    public async Task SendCtrlCAsync(Process app, CancellationToken ct) =>
        await Tools.RunAsync(
            CtrlCHelper,
            ct,
            "send",
            app.Id.ToString(CultureInfo.InvariantCulture)
        );

    /// <summary>The helper started the app, so Process.ExitCode refuses it; GetExitCodeProcess doesn't.</summary>
    public int ExitCodeOf(Process app)
    {
        if (!GetExitCodeProcess(app.SafeHandle, out uint code))
            throw new InvalidOperationException(
                $"GetExitCodeProcess failed: {Marshal.GetLastWin32Error()}"
            );
        return unchecked((int)code);
    }

    public string FileSystemOf(string path) =>
        new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)) ?? path).DriveFormat;

    /// <summary>
    /// NTFS: the share's <c>metadata</c> option stores modes and owners as extended attributes, so any owner works.
    /// FAT32/exFAT: nothing is stored. Every file is 777 and owned by root, and chown "succeeds" without effect.
    /// </summary>
    public ShareBehaviour ShareBehaviour(bool volumeKeepsLinuxMetadata) =>
        volumeKeepsLinuxMetadata
            ? new(
                KeepsModes: true,
                FixedMode: "",
                NewFileOwner: "0:0",
                AllowedOwner: "1000:1000",
                OwnerAfterChown: "1000:1000",
                ForbiddenOwner: null
            )
            : new(
                KeepsModes: false,
                FixedMode: "777",
                NewFileOwner: "0:0",
                AllowedOwner: "1000:1000",
                OwnerAfterChown: "0:0",
                ForbiddenOwner: null
            );

    public async Task AssertOpenVmmHasNoFirewallRuleAsync(CancellationToken ct)
    {
        ProcessStartInfo psi = new("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "Get-NetFirewallApplicationFilter | Where-Object { $_.Program -like '*\\openvmm.exe' } | ForEach-Object { $_.Program }",
            },
        };
        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start powershell.exe.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        Assert.True(p.ExitCode == 0, $"Reading firewall rules failed: {await stderr}");
        string rules = (await stdout).Trim();
        Assert.True(rules.Length == 0, $"Firewall rules mention openvmm.exe:\n{rules}");
    }

    static string CtrlCHelper => Tools.Path("tests/Tools", "CtrlC");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize,
            cntUsage,
            th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID,
            cntThreads,
            th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool Process32FirstW(nint snap, ref PROCESSENTRY32W e);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool Process32NextW(nint snap, ref PROCESSENTRY32W e);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(nint h);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
}
