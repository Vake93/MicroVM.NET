using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using MicroVM.Hosting;
using Xunit.Sdk;
using Xunit.v3;

[assembly: Parallelization(Mode = ParallelMode.None)]
[assembly: AssemblyFixture(typeof(MicroVM.VmTests.VmFailureDetails))]

namespace MicroVM.VmTests;

/// <summary>
/// xUnit doesn't report <see cref="VmFailedException.ConsoleTail"/>, so this writes it into the test's output, which
/// the TRX file keeps (artifacts/test-results).
/// </summary>
public sealed class VmFailureDetails : IDisposable
{
    private readonly ConditionalWeakTable<Exception, object> _seen = [];

    public VmFailureDetails() => AppDomain.CurrentDomain.FirstChanceException += OnException;

    public void Dispose() => AppDomain.CurrentDomain.FirstChanceException -= OnException;

    private void OnException(object? sender, FirstChanceExceptionEventArgs e)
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
        private readonly StringBuilder _all = new();
        private readonly Lock _lock = new();
        private TaskCompletionSource _changed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _from;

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
