using MicroVM.Hosting;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MicroVM.VmTests;

internal static class VmTest
{
    /// <summary>Skip with the host's reason when it can't run VMs. Set MICROVM_REQUIRE_VM=1 to make that a failure.</summary>
    public static void RequireHypervisor()
    {
        HostCapabilities caps = LinuxVm.GetCapabilities();
        if (caps.CanRun)
            return;
        if (Environment.GetEnvironmentVariable("MICROVM_REQUIRE_VM") == "1")
            Assert.Fail("This job expects a hypervisor: " + caps.Reason);
        Assert.Skip(caps.Reason ?? "This host can't run VMs.");
    }

    public static CancellationToken Timeout(TimeSpan t)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        cts.CancelAfter(t);
        return cts.Token;
    }

    /// <summary>Watches console output for text, after a starting point.</summary>
    public sealed class ConsoleWatcher
    {
        readonly StringBuilder _all = new();
        readonly Lock _lock = new();
        TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _from;

        public ConsoleWatcher(IVmInstance vm)
        {
            vm.ConsoleOutput += d => Append(Encoding.UTF8.GetString(d.Span));
            Append(vm.ReadConsoleTail());
        }

        public ConsoleWatcher() { }

        public void Append(string s)
        {
            lock (_lock)
            {
                _all.Append(s);
                _changed.TrySetResult();
                _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public string Text
        {
            get
            {
                lock (_lock)
                    return _all.ToString();
            }
        }

        public async Task WaitForAsync(string text, CancellationToken ct)
        {
            while (true)
            {
                Task changed;
                lock (_lock)
                {
                    int i = _all.ToString().IndexOf(text, _from, StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        _from = i + text.Length;
                        return;
                    }
                    changed = _changed.Task;
                }
                try
                {
                    await changed.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException(
                        $"Timed out waiting for '{text}'. Console:\n{Tail(4000)}"
                    );
                }
            }
        }

        public string Tail(int n)
        {
            string t = Text;
            return t.Length <= n ? t : t[^n..];
        }
    }
}
