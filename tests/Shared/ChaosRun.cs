using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace MicroVM.Tests;

/// <summary>A call gave a wrong result, as opposed to failing.</summary>
internal sealed class ChaosException(string message) : Exception(message);

/// <summary>
/// Many random calls at once for a few seconds, and what went wrong in them. The seed chooses what each worker does, but
/// not how the calls meet, so a failure may take several runs to come back. For a longer run, or with other calls, set
/// MICROVM_CHAOS_SECONDS and MICROVM_CHAOS_SEED.
/// </summary>
internal sealed class ChaosRun
{
    private const int MaxProblems = 5;
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentQueue<string> _problems = new();
    private readonly ConcurrentDictionary<string, int> _counts = new();
    private long _lastId;

    public int Seed { get; } = Setting("MICROVM_CHAOS_SEED", 1);

    public TimeSpan Duration { get; } = TimeSpan.FromSeconds(Setting("MICROVM_CHAOS_SECONDS", 5));

    /// <summary>What each worker does over and over. It names its call first, for the report.</summary>
    public delegate Task Call(Random random, long id, Action<string> name, CancellationToken ct);

    public async Task RunAsync(int workers, Call call)
    {
        // Tasks that failed before this, in other tests, aren't ours to report.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            Stopwatch time = Stopwatch.StartNew();
            await Task.WhenAll(
                Enumerable
                    .Range(0, workers)
                    .Select(w => Task.Run(() => WorkAsync(new(unchecked(Seed * 100_003 + w)))))
            );

            async Task WorkAsync(Random random)
            {
                while (time.Elapsed < Duration && _problems.Count < MaxProblems)
                    await RunOneAsync(call, random);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    public void AddProblem(string problem) => _problems.Enqueue(problem);

    /// <summary>A call may leave something behind for a moment, but it has to go.</summary>
    public async Task ExpectAsync(string what, int expected, TimeSpan within, Func<int> count)
    {
        Stopwatch time = Stopwatch.StartNew();
        while (count() != expected && time.Elapsed < within)
            await Task.Delay(20);
        if (count() is int left && left != expected)
            AddProblem($"{what}: {left}, not {expected}.");
    }

    public void AssertNoProblems()
    {
        string calls = string.Join(
            '\n',
            _counts
                .OrderBy(c => c.Key, StringComparer.Ordinal)
                .Select(c => string.Create(CultureInfo.InvariantCulture, $"  {c.Value, 6} {c.Key}"))
        );
        string report = $"Seed {Seed}, {_lastId} calls:\n{calls}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        Assert.True(
            _problems.IsEmpty,
            $"{string.Join("\n\n", _problems.Take(MaxProblems))}\n\n{report}"
        );
    }

    private static int Setting(string name, int otherwise) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? int.Parse(value, CultureInfo.InvariantCulture)
            : otherwise;

    private async Task RunOneAsync(Call call, Random random)
    {
        long id = Interlocked.Increment(ref _lastId);
        string name = "";
        using CancellationTokenSource hang = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        hang.CancelAfter(HangTimeout);
        try
        {
            // The second wait is for a call that doesn't react to its token either.
            await call(random, id, n => name = n, hang.Token)
                .WaitAsync(HangTimeout + TimeSpan.FromSeconds(10));
        }
        catch (Exception e)
        {
            string hung = hang.IsCancellationRequested || e is TimeoutException ? " hung" : "";
            AddProblem($"Call {id} ({name}){hung}: {e}");
        }
        _counts.AddOrUpdate(name, 1, (_, n) => n + 1);
    }

    private void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) =>
        AddProblem($"Nobody observed a failed task: {e.Exception}");
}
