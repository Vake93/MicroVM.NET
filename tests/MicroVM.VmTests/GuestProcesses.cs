namespace MicroVM.VmTests;

/// <summary>Waiting for guest processes to start and to end, for up to 5 s.</summary>
internal static class GuestProcesses
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>Waits for a guest process with exactly this command line.</summary>
    public static async Task WaitForProcessAsync(this LinuxVm vm, string commandLine)
    {
        Stopwatch deadline = Stopwatch.StartNew();
        string[] running;
        do
        {
            running = await ProcessesAsync(vm);
            if (running.Any(l => l.EndsWith(" " + commandLine, StringComparison.Ordinal)))
                return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        } while (deadline.Elapsed < Limit);
        Assert.Fail($"'{commandLine}' did not start:\n{string.Join('\n', running)}");
    }

    /// <summary>Waits for every guest process whose command line holds <paramref name="args"/> to end.</summary>
    public static async Task AssertNoProcessAsync(this LinuxVm vm, string args)
    {
        Stopwatch deadline = Stopwatch.StartNew();
        string[] left;
        do
        {
            left =
            [
                .. (await ProcessesAsync(vm)).Where(l =>
                    l.Contains(args, StringComparison.Ordinal)
                ),
            ];
            if (left.Length == 0)
                return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        } while (deadline.Elapsed < Limit);
        Assert.Fail($"'{args}' is still running:\n{string.Join('\n', left)}");
    }

    /// <summary>One line per process: pid, state and command line.</summary>
    private static async Task<string[]> ProcessesAsync(LinuxVm vm)
    {
        ExecResult ps = await vm.ExecAsync(
            ["ps", "-o", "pid,stat,args"],
            VmTest.Timeout(TimeSpan.FromSeconds(60))
        );
        Assert.Equal(0, ps.ExitCode);
        return ps.StandardOutput.Split('\n');
    }
}
