// Runs a build command in a Linux VM, like `docker run --rm -v host:guest image command`, and exits with its code.
//   LinuxBuild [--cpus N] [--memory MB] [--disk GB] [--share HOST GUEST]... [--share-ro HOST GUEST]... [--env NAME=VALUE]...
//              [--workdir DIR] <image> -- command args...
// Files written outside the shares go to a temporary disk of at most --disk GB, a file on this machine that grows as needed
// and is gone when the VM stops. --disk 0 keeps them in guest memory, of which they can use half. Ctrl+C stops the VM.
using System.Diagnostics;
using System.Globalization;
using MicroVM;

int cpus = Environment.ProcessorCount;
int memory = 4096;
int disk = 60;
string? image = null;
string? workdir = null;
List<string>? command = null;
List<Share> shares = [];
Dictionary<string, string> env = [];
try
{
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--cpus":
                cpus = int.Parse(args[++i], CultureInfo.InvariantCulture);
                break;
            case "--memory":
                memory = int.Parse(args[++i], CultureInfo.InvariantCulture);
                break;
            case "--disk":
                disk = int.Parse(args[++i], CultureInfo.InvariantCulture);
                break;
            case "--share":
                shares.Add(new Share(Path.GetFullPath(args[++i]), args[++i]));
                break;
            case "--share-ro":
                shares.Add(new Share(Path.GetFullPath(args[++i]), args[++i]) { ReadOnly = true });
                break;
            case "--env":
                string pair = args[++i];
                int eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq <= 0)
                    throw new FormatException($"--env {pair}: expected NAME=VALUE.");
                env[pair[..eq]] = pair[(eq + 1)..];
                break;
            case "--workdir":
                workdir = args[++i];
                break;
            case "--":
                command = [.. args[(i + 1)..]];
                i = args.Length;
                break;
            default:
                if (image is not null)
                    throw new FormatException(
                        $"Unexpected argument '{args[i]}'. Put -- before the command."
                    );
                image = args[i];
                break;
        }
    }
}
catch (Exception e) when (e is IndexOutOfRangeException or FormatException or OverflowException)
{
    Console.Error.WriteLine($"error: {e.Message}");
    image = null;
}
if (image is null || command is null || command.Count == 0)
{
    Console.Error.WriteLine(
        "usage: LinuxBuild [--cpus N] [--memory MB] [--disk GB] [--share HOST GUEST]... [--share-ro HOST GUEST]... "
            + "[--env NAME=VALUE]... [--workdir DIR] <image> -- command args..."
    );
    return 2;
}

using CancellationTokenSource stop = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // keep running until the VM is down
    Console.Error.WriteLine("[LinuxBuild] Ctrl+C: stopping the VM...");
    stop.Cancel();
};

Stopwatch clock = Stopwatch.StartNew();
Console.Error.WriteLine(
    $"[LinuxBuild] {image}, {cpus} CPUs, {memory} MB, {(disk == 0 ? "no disk" : $"{disk} GB disk")}: {string.Join(' ', command)}"
);
TempDisk? tempDisk = null;
LinuxVm vm;
try
{
    if (disk > 0)
        tempDisk = await TempDisk.CreateAsync(disk * (1L << 30), cancellationToken: stop.Token);
    vm = await LinuxVm.StartAsync(
        new LinuxVmOptions
        {
            Image = image,
            Cpus = cpus,
            MemoryMb = memory,
            TempDisk = tempDisk,
            Command = command,
            Environment = env,
            WorkingDirectory = workdir,
            Shares = shares,
            // Builds only download from the internet, and run code we didn't write: keep them off the LAN and host.
            Network = new() { Access = NetworkAccess.Public },
        },
        stop.Token
    );
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("[LinuxBuild] Cancelled.");
    return 130;
}
catch (Exception e) when (e is LinuxVmException or ArgumentException)
{
    Console.Error.WriteLine($"[LinuxBuild] error: {e.Message}");
    if (e is VmFailedException f && f.ConsoleTail.Length > 0)
        Console.Error.WriteLine("--- console ---\n" + f.CleanConsoleTail);
    return 1;
}

await using (tempDisk) // after a failed start, the end of the process deletes it
await using (vm)
{
    Console.Error.WriteLine($"[LinuxBuild] VM ready after {clock.Elapsed.TotalSeconds:F0} s.");
    IVmProcess main = vm.MainProcess
        ?? throw new InvalidOperationException("The VM has no main process.");
    // A build is not interactive (like `docker run` without -i): a prompt reads end of file instead of waiting.
    await main.StandardInput.DisposeAsync();
    Task stdout = main.StandardOutput.CopyToAsync(Console.OpenStandardOutput());
    Task stderr = main.StandardError.CopyToAsync(Console.OpenStandardError());
    int exitCode;
    try
    {
        exitCode = await main.WaitForExitAsync(stop.Token);
        await Task.WhenAll(stdout, stderr);
    }
    catch (OperationCanceledException)
    {
        await vm.StopAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        Console.Error.WriteLine("[LinuxBuild] Cancelled.");
        return 130;
    }
    catch (VmFailedException e)
    {
        Console.Error.WriteLine(
            $"[LinuxBuild] error: {e.Message}\n--- console ---\n{e.CleanConsoleTail}"
        );
        return 1;
    }
    await vm.StopAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    Console.Error.WriteLine(
        $"[LinuxBuild] Exit code {exitCode} after {clock.Elapsed.TotalMinutes:F1} min."
    );
    return exitCode;
}
