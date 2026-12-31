using MicroVM.Agent;

namespace MicroVM;

/// <summary><see cref="LinuxVm.RunInteractiveAsync"/>: this app's console connected to a guest process.</summary>
internal static class InteractiveSession
{
    private const int InputPollMs = 100;

    private static readonly TimeSpan ResizePoll = TimeSpan.FromMilliseconds(250);

    public static async Task<int> RunAsync(
        LinuxVm vm,
        IReadOnlyList<string> command,
        ExecOptions? options,
        IHostPlatform host,
        CancellationToken ct
    )
    {
        options ??= new ExecOptions();
        bool attached = !Console.IsInputRedirected && !Console.IsOutputRedirected;
        TerminalSize? terminal = options.Terminal ?? (attached ? WindowSize() : null);

        IVmProcess process = await vm.StartProcessAsync(
                command,
                options with
                {
                    Terminal = terminal,
                },
                ct
            )
            .ConfigureAwait(false);
        await using ConfiguredAsyncDisposable processScope = process.ConfigureAwait(false);
        // Raw mode only once the process runs, so Ctrl+C can still cancel a slow start.
        IHostConsole? console = attached && terminal is not null ? host.OpenRawConsole() : null;
        // Without a console, standard input as it is: piped to the guest until it ends. Disposing restores the console.
        using IHostInput stdin = console ?? host.OpenStandardInput();

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task output = CopyAsync(process.StandardOutput, Console.OpenStandardOutput(), ct);
        Task errors = CopyAsync(process.StandardError, Console.OpenStandardError(), ct);
        Task input = Task.Factory.StartNew(
            () => PumpInput(stdin, process, stop.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );
        Task resize =
            console is not null && options.Terminal is null
                ? FollowResizeAsync(console, process, terminal ?? default, stop.Token)
                : Task.CompletedTask;
        try
        {
            Task<int> exit = process.WaitForExitAsync(ct);
            // The copies end at exit. One that fails sooner (a full disk, a closed pipe) ends the session: with nobody
            // reading its output, the process could block forever.
            List<Task> running = [exit, output, errors];
            while (running.Count > 0)
            {
                Task done = await Task.WhenAny(running).ConfigureAwait(false);
                await done.ConfigureAwait(false);
                running.Remove(done);
            }
            return await exit.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await resize.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // Reads time out, so the pump is gone before we return and takes none of the app's input.
            await input.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static TerminalSize WindowSize() =>
        new(Math.Max(1, Console.WindowWidth), Math.Max(1, Console.WindowHeight));

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        byte[] buffer = new byte[AgentProtocol.OutputChunk];
        int n;
        while ((n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            await to.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private static void PumpInput(IHostInput input, IVmProcess process, CancellationToken stop)
    {
        byte[] buffer = new byte[AgentProtocol.OutputChunk];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                int n = input.Read(buffer, InputPollMs);
                if (n < 0)
                {
                    process.StandardInput.DisposeAsync().AsTask().GetAwaiter().GetResult(); // EOF for the guest
                    return;
                }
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

    private static async Task FollowResizeAsync(
        IHostConsole console,
        IVmProcess process,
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
    private static bool IsEndOfSession(Exception e) =>
        e
            is OperationCanceledException
                or InvalidOperationException
                or ObjectDisposedException
                or IOException
                or LinuxVmException;
}
