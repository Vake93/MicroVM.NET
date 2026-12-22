using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using MicroVM.Hosting;

[assembly: CollectionBehavior(DisableTestParallelization = true)]
[assembly: AssemblyFixture(typeof(MicroVM.VmTests.VmFailureDetails))]

namespace MicroVM.VmTests;

/// <summary>
/// xUnit reports an exception's message and stack trace, not <see cref="VmFailedException.ConsoleTail"/>. This writes
/// the tail of every VmFailedException into the output of the test that saw it, which the TRX file keeps
/// (artifacts/test-results). Tests that expect the exception get the extra output too; it's harmless.
/// </summary>
public sealed class VmFailureDetails : IDisposable
{
    readonly ConditionalWeakTable<Exception, object> _seen = [];

    public VmFailureDetails() => AppDomain.CurrentDomain.FirstChanceException += OnException;

    public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= OnException;

    void OnException(object? sender, FirstChanceExceptionEventArgs e)
    {
        // Once per exception: a rethrow raises the event again.
        if (e.Exception is not VmFailedException failed || !_seen.TryAdd(failed, this))
            return;
        try
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"VmFailedException: {failed.Message}\n--- console tail ---\n{failed.ConsoleTail}\n--- end of console tail ---"
            );
        }
        catch (InvalidOperationException) { } // no test is running
    }
}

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
