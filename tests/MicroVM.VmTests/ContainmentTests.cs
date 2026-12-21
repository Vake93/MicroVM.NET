using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MicroVM.VmTests;

/// <summary>M1: ending the .NET process the way Task Manager does leaves no openvmm process behind.</summary>
[Trait("Category", "Vm")]
public partial class ContainmentTests
{
    [Fact]
    public async Task KillingTheHostProcessKillsOpenVmm()
    {
        VmTest.RequireHypervisor();
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows containment test.");
        var ct = VmTest.Timeout(TimeSpan.FromMinutes(3));

        var shell = Tools.Path("samples", "Shell", "Shell.exe");
        var psi = new ProcessStartInfo(shell, "alpine")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            Environment =
            {
                ["MICROVM_RUNTIME_DIR"] = Path.Combine(AppContext.BaseDirectory, "microvm-runtime"),
            },
        };
        using var host = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        var console = new VmTest.ConsoleWatcher();
        var stderr = new StringBuilder();
        // Raw reads: the shell prompt has no newline, so line-based events would never deliver it.
        _ = Task.Run(
            async () =>
            {
                var buf = new char[4096];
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

            var children = ChildProcessIds(host.Id)
                .Select(TryGetProcess)
                .OfType<Process>()
                .Where(p => p.ProcessName == "openvmm")
                .ToList();
            openvmm = Assert.Single(children);

            host.Kill(); // TerminateProcess, as Task Manager's "End task" does for a console app
            await host.WaitForExitAsync(ct);

            var gone = openvmm.WaitForExit(TimeSpan.FromSeconds(10));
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

    internal static List<int> ChildProcessIds(int parent)
    {
        var result = new List<int>();
        var snap = CreateToolhelp32Snapshot(
            0x2 /* TH32CS_SNAPPROCESS */
            ,
            0
        );
        if (snap == -1)
            throw new InvalidOperationException("CreateToolhelp32Snapshot failed");
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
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
    static extern bool GetExitCodeProcess(
        Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        out uint exitCode
    );

    /// <summary>Exit code of a process this test did not start (Process.ExitCode refuses those).</summary>
    internal static int ExitCodeOf(Process p)
    {
        if (!GetExitCodeProcess(p.SafeHandle, out var code))
            throw new InvalidOperationException(
                $"GetExitCodeProcess failed: {Marshal.GetLastWin32Error()}"
            );
        return unchecked((int)code);
    }
}
