// Runs a Docker image's main process in a VM and shows its output, like `docker run`.
//   Run [--memory MB] [--cpus N] [--archive] <image> [-- command args...]
// Ctrl+C stops the VM cleanly: SIGTERM to the process, a grace period, then power off.
using MicroVM;

var memory = 512;
var cpus = 1;
var archive = false;
string? image = null;
List<string>? command = null;
string? logPath = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--memory":
            memory = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
            break;
        case "--cpus":
            cpus = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
            break;
        case "--archive":
            archive = true;
            break;
        case "--log":
            logPath = args[++i];
            break; // status lines also go to this file (used by the VM tests)
        case "--":
            command = [.. args[(i + 1)..]];
            i = args.Length;
            break;
        default:
            image = args[i];
            break;
    }
}
if (image is null)
{
    Console.Error.WriteLine(
        "usage: Run [--memory MB] [--cpus N] [--archive] <image> [-- command args...]"
    );
    return 2;
}

void Status(string line)
{
    Console.Error.WriteLine(line);
    if (logPath is not null)
        File.AppendAllText(logPath, line + Environment.NewLine);
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // keep running until the VM is down
    Status("Ctrl+C: stopping the VM...");
    stop.Cancel();
};

LinuxVm vm;
try
{
    vm = await LinuxVm.StartAsync(
        new LinuxVmOptions
        {
            Image = archive ? ImageRef.FromArchive(image) : ImageRef.FromRegistry(image),
            Command = command,
            MemoryMb = memory,
            Cpus = cpus,
        },
        stop.Token
    );
}
catch (OperationCanceledException)
{
    Status("Cancelled.");
    return 130;
}
catch (LinuxVmException e)
{
    Status($"error: {e.Message}");
    if (e is VmFailedException f && f.ConsoleTail.Length > 0)
        Console.Error.WriteLine("--- console ---\n" + f.ConsoleTail);
    return 1;
}

var exitCode = 0;
await using (vm)
{
    Status("Ready.");
    var main = vm.MainProcess;
    if (main is null)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stop.Token);
        }
        catch (OperationCanceledException) { }
    }
    else
    {
        var stdout = main.StandardOutput.CopyToAsync(Console.OpenStandardOutput());
        var stderr = main.StandardError.CopyToAsync(Console.OpenStandardError());
        try
        {
            exitCode = await main.WaitForExitAsync(stop.Token);
            await Task.WhenAll(stdout, stderr);
            Status($"The main process exited with code {exitCode}.");
        }
        catch (OperationCanceledException) { }
        catch (VmFailedException e)
        {
            Status($"error: {e.Message}\n--- console ---\n{e.ConsoleTail}");
            return 1;
        }
    }
    await vm.StopAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    Status("Stopped.");
}
return exitCode;
