namespace MicroVM.VmTests;

/// <summary>
/// A console sample (samples/Run, samples/Nginx) started the way a user's terminal runs it, so a test can press
/// Ctrl+C on it. The sample writes its progress to a log file, which this reads. Disposing kills the sample if it is
/// still running, copies the log to the test output and deletes it.
/// </summary>
internal sealed class ConsoleSample : IDisposable
{
    readonly IHostDriver _host = HostDriver.Current;
    readonly Process _process;
    readonly string _logPath;

    ConsoleSample(Process process, string logPath)
    {
        _process = process;
        _logPath = logPath;
    }

    public int Id => _process.Id;

    /// <summary>What the sample has logged so far.</summary>
    public string Log => File.Exists(_logPath) ? File.ReadAllText(_logPath) : "";

    /// <summary>Starts samples/<paramref name="project"/> with <c>--log</c> and the given arguments.</summary>
    public static async Task<ConsoleSample> StartAsync(
        string project,
        CancellationToken ct,
        params string[] args
    )
    {
        string logPath = Path.Combine(
            Path.GetTempPath(),
            $"microvm-{project.ToLowerInvariant()}-{Guid.NewGuid():N}.log"
        );
        Process process = await HostDriver.Current.StartConsoleAppAsync(
            Tools.Path("samples", project),
            ct,
            ["--log", logPath, .. args]
        );
        return new(process, logPath);
    }

    /// <summary>Waits until the log contains <paramref name="text"/>; fails with the log if it doesn't in time.</summary>
    public async Task WaitForLogAsync(string text, TimeSpan timeout, CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!Log.Contains(text, StringComparison.Ordinal))
        {
            if (sw.Elapsed > timeout)
                Assert.Fail($"The sample did not log \"{text}\" within {timeout}. Log:\n{Log}");
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Presses Ctrl+C and waits up to 30 s for the sample to exit. Returns its exit code.</summary>
    public async Task<int> PressCtrlCAndWaitForExitAsync(CancellationToken ct)
    {
        await _host.SendCtrlCAsync(_process, ct);
        try
        {
            await _process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"The sample did not exit within 30 s of Ctrl+C. Log:\n{Log}");
        }
        return _host.ExitCodeOf(_process);
    }

    public void Dispose()
    {
        if (!_process.HasExited)
            _process.Kill(entireProcessTree: true);
        _process.Dispose();
        TestContext.Current.TestOutputHelper?.WriteLine($"--- sample log ---\n{Log}");
        File.Delete(_logPath);
    }
}
