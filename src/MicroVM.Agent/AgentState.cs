using System.Diagnostics;

namespace MicroVM.Agent;

/// <summary>State shared by all calls: configuration, the calls in progress and shutdown.</summary>
[SupportedOSPlatform("linux")]
internal sealed class AgentState
{
    /// <summary>Well below the 10 s that the host gives the power-off after the grace period.</summary>
    private static readonly TimeSpan MaxOutputTime = TimeSpan.FromSeconds(5);

    private int _configureStarted;
    private volatile bool _configured;
    private int _shuttingDown;
    private int _activeCalls;
    private long _lastOutput;

    public bool IsConfigured => _configured;

    public bool IsShuttingDown => Volatile.Read(ref _shuttingDown) == 1;

    public static void PowerOff()
    {
        GuestShares.UnmountAll();
        Mounts.UnmountTempDisk();
        Native.sync();
        Native.reboot(Native.RB_POWER_OFF);
    }

    /// <summary>Runs <paramref name="configure"/>, once in the VM's life.</summary>
    public void Configure(Action configure)
    {
        if (Interlocked.Exchange(ref _configureStarted, 1) != 0)
            throw new AgentException("Configure was already sent.");
        configure();
        _configured = true;
    }

    public void CallStarted() => Interlocked.Increment(ref _activeCalls);

    public void CallEnded() => Interlocked.Decrement(ref _activeCalls);

    /// <summary>A Connect call has sent some of its server's output.</summary>
    public void OutputSent() => Volatile.Write(ref _lastOutput, Environment.TickCount64);

    /// <summary>SIGTERM everything, wait for the grace period, SIGKILL, sync, power off. Runs once.</summary>
    public void BeginShutdown(TimeSpan grace)
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                Native.kill(-1, Native.SIGTERM); // from PID 1: every process except init
                Stopwatch deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < grace && ProcFs.CountUserProcesses() > 0)
                    await Task.Delay(5).ConfigureAwait(false);
                Native.kill(-1, Native.SIGKILL);
                // Let calls finish: an Exec once the host has read its exit, a Connect once the host has its output.
                deadline.Restart();
                while (
                    Volatile.Read(ref _activeCalls) > 0
                    && (deadline.ElapsedMilliseconds < 100 || IsOutputMoving())
                    && deadline.Elapsed < MaxOutputTime
                )
                    await Task.Delay(2).ConfigureAwait(false);
            }
            finally
            {
                PowerOff();
            }
        });
    }

    /// <summary>The host reads the output of a Connect call, but slowly.</summary>
    private bool IsOutputMoving() => Environment.TickCount64 - Volatile.Read(ref _lastOutput) < 500;
}

/// <summary>Reads /proc. Never waits on or reaps processes.</summary>
[SupportedOSPlatform("linux")]
internal static class ProcFs
{
    /// <summary>Processes other than init and kernel threads (kthreadd, pid 2, and its children).</summary>
    public static int CountUserProcesses()
    {
        int count = 0;
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out int pid) || pid <= 2)
                continue;
            try
            {
                string stat = File.ReadAllText(dir + "/stat");
                int close = stat.LastIndexOf(')');
                string[] fields = stat[(close + 2)..].Split(' ');
                // fields[0] = state, fields[1] = ppid
                if (fields[0] == "Z")
                    continue; // being reaped
                if (fields[1] == "2")
                    continue; // kernel thread
                count++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // exited meanwhile
        }
        return count;
    }
}
