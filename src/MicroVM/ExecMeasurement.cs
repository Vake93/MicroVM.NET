using System.Diagnostics;

namespace MicroVM;

/// <summary>Times one process in a VM, from its creation to the first of the calls below. Later calls do nothing.</summary>
internal sealed class ExecMeasurement
{
    /// <summary>error.type for a process that was still running when its IVmProcess was disposed.</summary>
    internal const string KilledError = "killed";

    private readonly long _began = Stopwatch.GetTimestamp();
    private int _ended;

    public ExecMeasurement() => VmMetrics.ExecStarted();

    /// <summary>A non-zero exit code is a normal result, so it isn't an error here either.</summary>
    public void Exited(int exitCode) => End(new TagList { { "process.exit.code", exitCode } });

    public void Killed() => End(new TagList { { "error.type", KilledError } });

    public void Failed(Exception e) =>
        End(new TagList { { "error.type", VmMetrics.ErrorType(e) } });

    private void End(in TagList tags)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            VmMetrics.ExecEnded(Stopwatch.GetElapsedTime(_began), tags);
    }
}
