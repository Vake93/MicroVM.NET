using System.Runtime.CompilerServices;

namespace MicroVM;

/// <summary><see cref="LinuxVm.RunInteractiveAsync(ExecOptions, CancellationToken)"/>: this app's console connected to a guest process.</summary>
internal static class InteractiveSession
{
    static readonly TimeSpan ResizePoll = TimeSpan.FromMilliseconds(250);

    public static async Task<int> RunAsync(
        LinuxVm vm,
        ExecOptions options,
        IHostPlatform host,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        bool attached = !Console.IsInputRedirected && !Console.IsOutputRedirected;
        TerminalSize? terminal = options.Terminal ?? (attached ? WindowSize() : null);

        VmProcess process = await vm.StartProcessAsync(options with { Terminal = terminal }, ct)
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable processScope = process.ConfigureAwait(false);
        // Raw mode only once the process runs, so Ctrl+C can still cancel a slow start.
        using IHostConsole? console =
            attached && terminal is not null ? host.OpenRawConsole() : null;

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task output = CopyAsync(process.StandardOutput, Console.OpenStandardOutput(), ct);
        Task errors = CopyAsync(process.StandardError, Console.OpenStandardError(), ct);
        Task input = console is not null
            ? Task.Factory.StartNew(
                () => PumpKeys(console, process, stop.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )
            : PumpStdinAsync(process, stop.Token);
        Task resize =
            console is not null && options.Terminal is null
                ? FollowResizeAsync(console, process, terminal ?? default, stop.Token)
                : Task.CompletedTask;
        try
        {
            int exitCode = await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll(output, errors).ConfigureAwait(false); // the streams end at exit
            return exitCode;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await resize.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // A redirected stdin can't always be cancelled: don't let a read that never returns hold us here.
            await input
                .WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    static TerminalSize WindowSize() =>
        new(Math.Max(1, Console.WindowWidth), Math.Max(1, Console.WindowHeight));

    static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        byte[] buffer = new byte[16 * 1024];
        int n;
        while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            await to.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    static void PumpKeys(IHostConsole console, VmProcess process, CancellationToken stop)
    {
        byte[] buffer = new byte[4096];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                int n = console.Read(buffer, timeoutMs: 100);
                if (n > 0)
                    process
                        .StandardInput.WriteAsync(buffer.AsMemory(0, n), stop)
                        .AsTask()
                        .GetAwaiter()
                        .GetResult();
            }
        }
        catch (Exception e) when (IsEndOfSession(e)) { }
    }

    static async Task PumpStdinAsync(VmProcess process, CancellationToken stop)
    {
        try
        {
            Stream stdin = Console.OpenStandardInput();
            await using ConfiguredAsyncDisposable stdinScope = stdin.ConfigureAwait(false);
            await stdin.CopyToAsync(process.StandardInput, stop).ConfigureAwait(false);
            await process.StandardInput.DisposeAsync().ConfigureAwait(false); // EOF for the guest
        }
        catch (Exception e) when (IsEndOfSession(e)) { }
    }

    static async Task FollowResizeAsync(
        IHostConsole console,
        VmProcess process,
        TerminalSize current,
        CancellationToken stop
    )
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(ResizePoll, stop).ConfigureAwait(false);
            (int columns, int rows) = console.Size;
            TerminalSize size = new(Math.Max(1, columns), Math.Max(1, rows));
            if (size == current)
                continue;
            current = size;
            try
            {
                await process.ResizeTerminalAsync(size, stop).ConfigureAwait(false);
            }
            catch (Exception e) when (IsEndOfSession(e))
            {
                return;
            }
        }
    }

    /// <summary>The process exited, the VM went away, or the session is stopping.</summary>
    static bool IsEndOfSession(Exception e) =>
        e
            is OperationCanceledException
                or InvalidOperationException
                or ObjectDisposedException
                or IOException
                or LinuxVmException;
}
