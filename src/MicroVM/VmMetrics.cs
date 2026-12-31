using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MicroVM;

/// <summary>
/// The VM and exec metrics, named after OpenTelemetry's conventions. The names are public API (SPEC section 5).
/// <see cref="StartMeasurement"/>, <see cref="ActiveVm"/> and <see cref="ExecMeasurement"/> decide what to record.
/// </summary>
internal static class VmMetrics
{
    /// <summary>From a quick command to a first start that downloads a large image, or a long-running process.</summary>
    private static readonly InstrumentAdvice<double> s_seconds = new()
    {
        HistogramBucketBoundaries =
        [
            0.005,
            0.01,
            0.025,
            0.05,
            0.1,
            0.25,
            0.5,
            1,
            2.5,
            5,
            10,
            30,
            60,
            120,
            300,
            600,
            1800,
            3600,
        ],
    };

    private static readonly Histogram<double> s_startDuration = Duration(
        "microvm.vm.start.duration",
        "Time to start a VM, including downloading and converting its image."
    );
    private static readonly Histogram<double> s_startPhaseDuration = Duration(
        "microvm.vm.start.phase.duration",
        "Time each phase of a VM start took."
    );
    private static readonly Counter<long> s_stops = LibraryMeter.Instance.CreateCounter<long>(
        "microvm.vm.stops",
        "{stop}",
        "Started VMs that have stopped."
    );
    private static readonly Histogram<double> s_execDuration = Duration(
        "microvm.exec.duration",
        "Time from starting a process in a VM until it ended. Leaves out the image's main process."
    );

    // Observed, not added to: a listener that attaches late still sees the VMs that were already running.
    private static long s_activeVms;
    private static long s_activeMemory;
    private static long s_activeExecs;

    static VmMetrics()
    {
        LibraryMeter.Instance.CreateObservableUpDownCounter(
            "microvm.vm.active",
            () => Interlocked.Read(ref s_activeVms),
            "{vm}",
            "VMs running now."
        );
        LibraryMeter.Instance.CreateObservableUpDownCounter(
            "microvm.vm.memory.limit",
            () => Interlocked.Read(ref s_activeMemory),
            "By",
            "Memory given to the VMs running now, whether they use it or not."
        );
        LibraryMeter.Instance.CreateObservableUpDownCounter(
            "microvm.exec.active",
            () => Interlocked.Read(ref s_activeExecs),
            "{process}",
            "Processes started in VMs and running now. Leaves out main processes."
        );
    }

    public static void VmStarted(TimeSpan duration, in TagList tags) =>
        s_startDuration.Record(duration.TotalSeconds, tags);

    public static void StartPhaseEnded(TimeSpan duration, string phase, string? errorType)
    {
        TagList tags = new() { { "microvm.vm.start.phase", phase } };
        AddErrorType(ref tags, errorType);
        s_startPhaseDuration.Record(duration.TotalSeconds, tags);
    }

    public static void VmBecameActive(long memoryBytes)
    {
        Interlocked.Increment(ref s_activeVms);
        Interlocked.Add(ref s_activeMemory, memoryBytes);
    }

    public static void ActiveVmEnded(long memoryBytes, bool requested)
    {
        Interlocked.Decrement(ref s_activeVms);
        Interlocked.Add(ref s_activeMemory, -memoryBytes);
        s_stops.Add(
            1,
            new KeyValuePair<string, object?>(
                "microvm.vm.stop.reason",
                requested ? "requested" : "unexpected"
            )
        );
    }

    public static void ExecStarted() => Interlocked.Increment(ref s_activeExecs);

    public static void ExecEnded(TimeSpan duration, in TagList tags)
    {
        Interlocked.Decrement(ref s_activeExecs);
        s_execDuration.Record(duration.TotalSeconds, tags);
    }

    /// <summary>OpenTelemetry leaves error.type out when nothing failed.</summary>
    public static void AddErrorType(ref TagList tags, string? errorType)
    {
        if (errorType is not null)
            tags.Add("error.type", errorType);
    }

    /// <summary>The exception's type. One name for a cancellation, whichever subclass reports it.</summary>
    public static string ErrorType(Exception e) =>
        (
            e is OperationCanceledException ? typeof(OperationCanceledException) : e.GetType()
        ).FullName
        ?? "_OTHER";

    private static Histogram<double> Duration(string name, string description) =>
        LibraryMeter.Instance.CreateHistogram(name, "s", description, advice: s_seconds);
}
