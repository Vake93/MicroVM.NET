#:project ../src/MicroVM/MicroVM.csproj
// Runs a Docker image's main process in a VM and shows its output, like `docker run`.
//
//   dotnet run samples/run.cs -- hello-world
//   dotnet run samples/run.cs -- alpine -- uname -a        arguments for the image, which are its command if it has no entrypoint
//
// Options: --memory MB, --cpus N, --archive FILE (an image from a `docker save` file).
// Ctrl+C stops the VM cleanly: SIGTERM to the process, up to 10 s to exit, then power off.
//
// Unlike with `docker run`, a main process never waits for whoever reads its output: when a stream has over 1 MiB unread,
// what follows is lost. For output that must be complete, set StartMainProcess to false and use StartProcessAsync.

using System.Globalization;
using MicroVM;

if (Parse(args) is not { } options)
{
    Console.Error.WriteLine(
        "usage: run [--memory MB] [--cpus N] <image> | --archive <file> [-- command args...]"
    );
    return 2;
}

using CancellationTokenSource stop = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // keep running until the VM is down
    stop.Cancel();
};

try
{
    await using LinuxVm vm = await LinuxVm.StartAsync(options, ShowProgress, stop.Token);
    if (vm.MainProcess is not { } main)
    {
        Console.Error.WriteLine("error: the image has no command; give one after --.");
        return 2;
    }

    // No input, like `docker run` without -i: a shell ends at once instead of waiting for commands.
    await main.StandardInput.DisposeAsync();

    // The process's output streams straight to ours, so `run ... > file` captures only what the image prints.
    Task output = Task.WhenAll(
        main.StandardOutput.CopyToAsync(Console.OpenStandardOutput()),
        main.StandardError.CopyToAsync(Console.OpenStandardError())
    );
    int exitCode;
    try
    {
        exitCode = await main.WaitForExitAsync(stop.Token);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
        Console.Error.WriteLine("Stopping...");
        await vm.StopAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        exitCode = 130;
    }
    await output; // also what the process printed while it was stopping
    return exitCode;
}
catch (VmFailedException e)
{
    Console.Error.WriteLine($"error: {e.Message}\n--- console ---\n{e.CleanConsoleTail}");
    return 1;
}
catch (ProcessStartException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return e.ExitCode; // as `docker run` does: 127 for a command that is not in the image
}
catch (Exception e) when (e is LinuxVmException or ArgumentException)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 130; // Ctrl+C while the VM was starting
}

// On stderr, so that stdout has only the image's output, and only in a terminal: a log doesn't want a line per percent.
static void ShowProgress(VmStartProgress progress)
{
    if (Console.IsErrorRedirected)
        return;
    string? line = progress switch
    {
        { DownloadedBytes: { } bytes, DownloadBytes: { } total } =>
            $"Downloading {progress.Percent}% ({bytes / 1e6:F1} of {total / 1e6:F1} MB)",
        { Stage: VmStartStage.PreparingDisk } => $"Preparing the disk {progress.Percent}%",
        { Stage: VmStartStage.Running } => "", // leave the line to the image's own output
        _ => null, // over in a moment
    };
    if (line is not null)
        Console.Error.Write($"\r{line, -50}\r");
}

// The VM's options; null when the arguments are wrong.
static LinuxVmOptions? Parse(string[] args)
{
    Queue<string> rest = new(args);
    ImageRef? image = null;
    int memory = 512;
    int cpus = 1;
    List<string>? command = null; // null: the image's own
    try
    {
        while (rest.TryDequeue(out string? arg))
        {
            switch (arg)
            {
                case "--memory":
                    memory = int.Parse(rest.Dequeue(), CultureInfo.InvariantCulture);
                    break;
                case "--cpus":
                    cpus = int.Parse(rest.Dequeue(), CultureInfo.InvariantCulture);
                    break;
                case "--archive" when image is null:
                    image = ImageRef.FromArchive(rest.Dequeue());
                    break;
                case "--":
                    command = [.. rest];
                    rest.Clear();
                    break;
                default: // a second image: most likely a command without the -- before it
                    if (image is not null)
                        return null;
                    image = ImageRef.FromRegistry(arg);
                    break;
            }
        }
    }
    catch (Exception e)
        when (e is InvalidOperationException or FormatException or OverflowException)
    {
        return null; // a missing value, or one that is not a number
    }
    if (image is null || command is [])
        return null;

    return new LinuxVmOptions
    {
        Image = image,
        Command = command,
        MemoryMb = memory,
        Cpus = cpus,
    };
}
