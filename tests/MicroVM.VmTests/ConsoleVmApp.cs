namespace MicroVM.VmTests;

/// <summary>
/// The vm-app test helper (tests/Tools/vm-app.cs) started the way a terminal runs it, so a test can press Ctrl+C on it.
/// Disposing kills it if still running and copies its log to the test output.
/// </summary>
internal sealed class ConsoleVmApp : IDisposable
{
    private readonly IHostDriver _host = HostDriver.Current;
    private readonly Process _process;
    private readonly string _logPath;

    private ConsoleVmApp(Process process, string logPath)
    {
        _process = process;
        _logPath = logPath;
    }

    public int Id => _process.Id;

    public string Log
    {
        get
        {
            if (!File.Exists(_logPath))
                return "";
            using FileStream log = new( // the app may be writing to it
                _logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite
            );
            using StreamReader reader = new(log);
            return reader.ReadToEnd();
        }
    }

    public static async Task<ConsoleVmApp> StartAsync(CancellationToken ct, params string[] args)
    {
        string logPath = Path.Combine(Path.GetTempPath(), $"microvm-vmapp-{Guid.NewGuid():N}.log");
        Process process = await HostDriver.Current.StartConsoleAppAsync(
            Tools.Path("vm-app"),
            ct,
            ["--runtime", Tools.RuntimeDirectory, "--log", logPath, .. args]
        );
        return new(process, logPath);
    }

    public async Task WaitForLogAsync(string text, TimeSpan timeout, CancellationToken ct)
    {
        bool logged = await FolderWatch.UntilAsync(
            Path.GetTempPath(),
            () => Log.Contains(text, StringComparison.Ordinal),
            timeout,
            ct,
            filter: Path.GetFileName(_logPath)
        );
        Assert.True(logged, $"The app did not log \"{text}\" within {timeout}. Log:\n{Log}");
    }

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
