namespace MicroVM.VmTests;

/// <summary>
/// M1 and M7: ending the .NET process the way Task Manager does (TerminateProcess) on Windows, or with SIGKILL on Linux,
/// leaves no openvmm process behind.
/// </summary>
[Trait("Category", "Vm")]
public class ContainmentTests
{
    [Fact]
    public async Task KillingTheHostProcessKillsOpenVmm()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));

        using ShellSample shell = ShellSample.Start();
        await shell.WaitUntilTheGuestAnswersAsync(ct);

        using Process openvmm = Assert.Single(HostDriver.OpenVmmProcessesUnder(shell.Id));

        try
        {
            await shell.KillAsync(ct);

            Assert.True(
                openvmm.WaitForExit(TimeSpan.FromSeconds(10)),
                $"openvmm (pid {openvmm.Id}) was still running 10 s after its host process was killed."
            );
        }
        finally
        {
            if (!openvmm.HasExited)
                openvmm.Kill();
        }
    }
}

/// <summary>The Shell sample with a VM booted to a shell prompt: the .NET process that owns openvmm.</summary>
file sealed class ShellSample : IDisposable
{
    readonly Process _process;
    readonly VmTest.ConsoleWatcher _console = new();
    readonly StringBuilder _stderr = new();

    ShellSample(Process process) => _process = process;

    public int Id => _process.Id;

    public static ShellSample Start()
    {
        ProcessStartInfo psi = new(Tools.Path("samples", "Shell"))
        {
            ArgumentList =
            {
                "--runtime",
                Path.Combine(AppContext.BaseDirectory, "microvm-runtime"),
                "alpine",
            },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        Process process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        ShellSample shell = new(process);
        shell.CaptureOutput();
        return shell;
    }

    /// <summary>Waits for the guest's shell prompt, then for the answer to a command typed at it.</summary>
    public async Task WaitUntilTheGuestAnswersAsync(CancellationToken ct)
    {
        try
        {
            await _console.WaitForAsync("# ", ct);
            await _process.StandardInput.WriteLineAsync("echo READY-$((1+1))".AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
            await _console.WaitForAsync("READY-2", ct);
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException($"{e.Message}\n--- Shell stderr ---\n{Stderr()}");
        }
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

    void CaptureOutput()
    {
        // Raw reads: the shell prompt has no newline, so line-based events would never deliver it.
        _ = Task.Run(async () =>
        {
            char[] buf = new char[4096];
            int n;
            while ((n = await _process.StandardOutput.ReadAsync(buf)) > 0)
                _console.Append(new string(buf, 0, n));
        });
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (_stderr)
                    _stderr.AppendLine(e.Data);
        };
        _process.BeginErrorReadLine();
    }

    string Stderr()
    {
        lock (_stderr)
            return _stderr.ToString();
    }
}
