namespace MicroVM.VmTests;

internal static class GuestProcesses
{
    /// <summary>Waits up to 5 s for every guest process whose command line holds <paramref name="args"/> to end.</summary>
    public static async Task AssertNoProcessAsync(this LinuxVm vm, string args)
    {
        Stopwatch deadline = Stopwatch.StartNew();
        string left;
        do
        {
            left = string.Join(
                '\n',
                (
                    await vm.ExecAsync(
                        ["ps", "-o", "pid,stat,args"],
                        VmTest.Timeout(TimeSpan.FromSeconds(60))
                    )
                )
                    .StdOut.Split('\n')
                    .Where(l => l.Contains(args, StringComparison.Ordinal))
            );
            if (left.Length == 0)
                return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Fail($"'{args}' is still running:\n{left}");
    }
}
