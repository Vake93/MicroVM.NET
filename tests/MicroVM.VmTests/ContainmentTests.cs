using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MicroVM.VmTests;

/// <summary>
/// M1 and M7: ending the .NET process the way Task Manager does (TerminateProcess) on Windows, or with SIGKILL on Linux,
/// leaves no openvmm process behind.
/// </summary>
[Trait("Category", "Vm")]
public partial class ContainmentTests
{
    [Fact]
    public async Task KillingTheHostProcessKillsOpenVmm()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));

        string shell = Tools.Path("samples", "Shell", "Shell.exe");
        ProcessStartInfo psi = new(shell)
        {
            ArgumentList =
            {
                "--runtime",
                Path.Combine(AppContext.BaseDirectory, "microvm-runtime"),
                "alpine",
            },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using Process host = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        VmTest.ConsoleWatcher console = new();
        StringBuilder stderr = new();
        // Raw reads: the shell prompt has no newline, so line-based events would never deliver it.
        _ = Task.Run(
            async () =>
            {
                char[] buf = new char[4096];
                int n;
                while ((n = await host.StandardOutput.ReadAsync(buf, ct)) > 0)
                    console.Append(new string(buf, 0, n));
            },
            ct
        );
        host.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (stderr)
                    stderr.AppendLine(e.Data);
        };
        host.BeginErrorReadLine();
        Process? openvmm = null;
        try
        {
            try
            {
                await console.WaitForAsync("# ", ct);
                await host.StandardInput.WriteLineAsync("echo READY-$((1+1))".AsMemory(), ct);
                await host.StandardInput.FlushAsync(ct);
                await console.WaitForAsync("READY-2", ct);
            }
            catch (TimeoutException e)
            {
                string err;
                lock (stderr)
                    err = stderr.ToString();
                throw new TimeoutException($"{e.Message}\n--- Shell stderr ---\n{err}");
            }

            List<Process> children =
            [
                .. DescendantProcessIds(host.Id)
                    .Select(TryGetProcess)
                    .OfType<Process>()
                    .Where(p => p.ProcessName == "openvmm"),
            ];
            openvmm = Assert.Single(children);

            // Windows: TerminateProcess, as Task Manager's "End task" does for a console app. Linux: SIGKILL.
            host.Kill();
            await host.WaitForExitAsync(ct);

            bool gone = openvmm.WaitForExit(TimeSpan.FromSeconds(10));
            Assert.True(
                gone,
                $"openvmm (pid {openvmm.Id}) was still running 10 s after its host process was killed."
            );
        }
        finally
        {
            if (!host.HasExited)
                host.Kill(entireProcessTree: true);
            if (openvmm is { HasExited: false })
                openvmm.Kill();
        }
    }

    internal static Process? TryGetProcess(int pid)
    {
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Children, grandchildren and so on. On Linux, openvmm runs under the supervisor shell.</summary>
    internal static List<int> DescendantProcessIds(int root)
    {
        List<int> result = [];
        Queue<int> next = new([root]);
        while (next.TryDequeue(out int pid))
            foreach (int child in ChildProcessIds(pid))
            {
                result.Add(child);
                next.Enqueue(child);
            }
        return result;
    }

    internal static List<int> ChildProcessIds(int parent)
    {
        if (OperatingSystem.IsLinux())
            return LinuxChildProcessIds(parent);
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

    /// <summary>
    /// From /proc/&lt;pid&gt;/stat: "pid (comm) state ppid ...". comm may hold spaces and parentheses, so the fields
    /// are read after the last ')'.
    /// </summary>
    static List<int> LinuxChildProcessIds(int parent)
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

    /// <summary>Exit code of a process this test did not start (Process.ExitCode refuses those).</summary>
    internal static int ExitCodeOf(Process p)
    {
        if (!GetExitCodeProcess(p.SafeHandle, out uint code))
            throw new InvalidOperationException(
                $"GetExitCodeProcess failed: {Marshal.GetLastWin32Error()}"
            );
        return unchecked((int)code);
    }
}
