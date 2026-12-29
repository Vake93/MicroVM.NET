namespace MicroVM.VmTests;

/// <summary>
/// vm-app with <c>--shell</c>, its input and output piped: RunInteractiveAsync without a terminal, in a .NET process
/// of its own that owns openvmm.
/// </summary>
internal sealed class PipedVmApp : IDisposable
{
    private readonly Process _process;
    private readonly VmTest.ConsoleWatcher _output = new();
    private readonly StringBuilder _stderr = new();

    private PipedVmApp(Process process) => _process = process;

    public int Id => _process.Id;

    /// <summary>Starts it on alpine with sh, or with <paramref name="command"/> when given.</summary>
    public static PipedVmApp Start(params string[] command) => StartWithOptions([], command);

    public static PipedVmApp StartWithTempDisk(string folder) =>
        StartWithOptions(["--temp-disk", folder], []);

    /// <summary>With <c>HTTP_PROXY</c> set. It applies to http URLs only, so not to registries.</summary>
    public static PipedVmApp StartWithHttpProxy(string proxy, params string[] command) =>
        StartWithOptions([], command, proxy);

    private static PipedVmApp StartWithOptions(
        string[] options,
        string[] command,
        string? proxy = null
    )
    {
        ProcessStartInfo psi = new(Tools.Path("vm-app"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (
            string arg in (string[])
                ["--runtime", Tools.RuntimeDirectory, .. options, "--shell", "alpine"]
        )
            psi.ArgumentList.Add(arg);
        if (command.Length > 0)
        {
            psi.ArgumentList.Add("--");
            foreach (string arg in command)
                psi.ArgumentList.Add(arg);
        }
        if (proxy is not null)
            psi.Environment["HTTP_PROXY"] = proxy;
        Process process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        PipedVmApp app = new(process);
        app.CaptureOutput();
        return app;
    }

    public async Task WriteLineAsync(string line, CancellationToken ct)
    {
        await _process.StandardInput.WriteAsync((line + "\n").AsMemory(), ct);
        await _process.StandardInput.FlushAsync(ct);
    }

    /// <summary>Ends the app's input, as the end of a file piped to it does.</summary>
    public void CloseInput() => _process.StandardInput.Close();

    /// <summary>Waits for <paramref name="text"/> on the app's stdout; fails with its stderr if it doesn't come.</summary>
    public async Task WaitForOutputAsync(string text, CancellationToken ct)
    {
        using CancellationTokenSource giveUp = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Task output = _output.WaitForAsync(text, giveUp.Token);
            Task exit = _process.WaitForExitAsync(giveUp.Token);
            if (await Task.WhenAny(output, exit) == exit)
                giveUp.CancelAfter(TimeSpan.FromSeconds(2)); // only what it wrote before can still come
            await output;
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException($"{e.Message}\n--- vm-app stderr ---\n{Stderr()}");
        }
        finally
        {
            await giveUp.CancelAsync();
        }
    }

    /// <summary>Waits up to 60 s for a status line on the app's stderr.</summary>
    public async Task WaitForStatusAsync(string text, CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (!Stderr().Contains(text, StringComparison.Ordinal))
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(60))
                throw new TimeoutException(
                    $"vm-app did not log \"{text}\".\n--- vm-app stderr ---\n{Stderr()}"
                );
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Lets the app stop its VM and exit by itself; disposing kills it, which leaves its VM's folder.</summary>
    public async Task<int> WaitForExitAsync(CancellationToken ct)
    {
        await _process.WaitForExitAsync(ct);
        return _process.ExitCode;
    }

    /// <summary>Windows: TerminateProcess, as Task Manager's "End task" does for a console app. Linux: SIGKILL.</summary>
    public async Task KillAsync(CancellationToken ct)
    {
        _process.Kill();
        await _process.WaitForExitAsync(ct);
    }

    public void Dispose()
    {
        if (!_process.HasExited)
            _process.Kill(entireProcessTree: true);
        _process.Dispose();
    }

    private void CaptureOutput()
    {
        // Raw reads: output without a newline would never reach a line-based event.
        _ = Task.Run(async () =>
        {
            char[] buf = new char[4096];
            int n;
            while ((n = await _process.StandardOutput.ReadAsync(buf)) > 0)
                _output.Append(new string(buf, 0, n));
        });
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (_stderr)
                    _stderr.AppendLine(e.Data);
        };
        _process.BeginErrorReadLine();
    }

    private string Stderr()
    {
        lock (_stderr)
            return _stderr.ToString();
    }
}
