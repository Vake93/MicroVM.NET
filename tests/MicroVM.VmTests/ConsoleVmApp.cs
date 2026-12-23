namespace MicroVM.VmTests;

/// <summary>
/// The VmApp test helper (tests/Tools/VmApp) started the way a terminal runs it, so a test can press Ctrl+C on it.
/// Reads the app's progress log; disposing kills it if still running and copies the log to the test output.
/// </summary>
internal sealed class ConsoleVmApp : IDisposable
{
    readonly IHostDriver _host = HostDriver.Current;
    readonly Process _process;
    readonly string _logPath;

    ConsoleVmApp(Process process, string logPath)
    {
        _process = process;
        _logPath = logPath;
    }

    public int Id => _process.Id;

    /// <summary>What the app has logged so far.</summary>
    public string Log => File.Exists(_logPath) ? File.ReadAllText(_logPath) : "";

    /// <summary>Starts VmApp with <c>--log</c> and the given arguments.</summary>
    public static async Task<ConsoleVmApp> StartAsync(CancellationToken ct, params string[] args)
    {
        string logPath = Path.Combine(Path.GetTempPath(), $"microvm-vmapp-{Guid.NewGuid():N}.log");
        Process process = await HostDriver.Current.StartConsoleAppAsync(
            Tools.Path("tests/Tools", "VmApp"),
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
                Assert.Fail($"The app did not log \"{text}\" within {timeout}. Log:\n{Log}");
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Presses Ctrl+C and waits up to 30 s for the app to exit. Returns its exit code.</summary>
    public async Task<int> PressCtrlCAndWaitForExitAsync(CancellationToken ct)
    {
        await _host.SendCtrlCAsync(_process, ct);
        try
        {
            await _process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"The app did not exit within 30 s of Ctrl+C. Log:\n{Log}");
        }
        return _host.ExitCodeOf(_process);
    }

    public void Dispose()
    {
        if (!_process.HasExited)
            _process.Kill(entireProcessTree: true);
        _process.Dispose();
        TestContext.Current.TestOutputHelper?.WriteLine($"--- app log ---\n{Log}");
        File.Delete(_logPath);
    }
}
