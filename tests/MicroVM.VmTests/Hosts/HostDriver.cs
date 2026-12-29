namespace MicroVM.VmTests.Hosts;

/// <summary>The driver for the OS the tests run on, and process-tree helpers built on it.</summary>
internal static class HostDriver
{
    private static readonly Lazy<IHostDriver> s_current = new(Create);

    public static IHostDriver Current => s_current.Value;

    private static IHostDriver Create()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsHostDriver();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            return new UnixHostDriver();
        throw new PlatformNotSupportedException("The VM tests run on Windows, Linux and macOS.");
    }

    public static List<Process> OpenVmmProcessesUnder(int root) =>
        [
            .. DescendantProcessIds(root)
                .Select(TryGetProcess)
                .OfType<Process>()
                .Where(p => p.ProcessName == "openvmm"),
        ];

    /// <summary>
    /// No openvmm that this test process started is left (others may run their own). A disposed VM's may take a moment
    /// to leave the process list.
    /// </summary>
    public static async Task AssertNoOwnOpenVmmAsync(CancellationToken ct)
    {
        List<Process> left = OpenVmmProcessesUnder(Environment.ProcessId);
        try
        {
            await Task.WhenAll(left.Select(p => p.WaitForExitAsync(ct)))
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        catch (TimeoutException)
        {
            Assert.Fail(
                "openvmm processes started by this test process are still running: "
                    + string.Join(", ", left.Where(p => !p.HasExited).Select(p => $"PID {p.Id}"))
            );
        }
    }

    private static List<int> DescendantProcessIds(int root)
    {
        List<int> result = [];
        Queue<int> next = new([root]);
        while (next.TryDequeue(out int pid))
            foreach (int child in Current.ChildProcessIds(pid))
            {
                result.Add(child);
                next.Enqueue(child);
            }
        return result;
    }

    private static Process? TryGetProcess(int pid)
    {
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null; // it exited
        }
    }
}
