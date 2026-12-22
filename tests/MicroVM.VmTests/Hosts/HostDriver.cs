namespace MicroVM.VmTests.Hosts;

/// <summary>The driver for the OS the tests run on, and process-tree helpers built on it.</summary>
internal static class HostDriver
{
    static readonly Lazy<IHostDriver> s_current = new(Create);

    public static IHostDriver Current => s_current.Value;

    static IHostDriver Create()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsHostDriver();
        if (OperatingSystem.IsLinux())
            return new LinuxHostDriver();
        throw new PlatformNotSupportedException("The VM tests run on Windows and Linux.");
    }

    /// <summary>The openvmm processes below a process: children, grandchildren and so on.</summary>
    public static List<Process> OpenVmmProcessesUnder(int root) =>
        [
            .. DescendantProcessIds(root)
                .Select(TryGetProcess)
                .OfType<Process>()
                .Where(p => p.ProcessName == "openvmm"),
        ];

    static List<int> DescendantProcessIds(int root)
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

    static Process? TryGetProcess(int pid)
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
