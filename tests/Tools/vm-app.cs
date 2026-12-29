#:project ../../src/MicroVM/MicroVM.csproj
// A console app that owns one VM, as the VM tests need it:
//   vm-app [--log FILE] [--port HOST:GUEST] [--runtime DIR] [--temp-disk DIR] [--shell] <image> [-- command args...]
// --temp-disk gives the VM a 1 GiB TempDisk with its file in DIR.
// Status lines go to stderr and FILE: "Ready." once the VM listens on its ports, then "Ctrl+C: stopping the VM..." and "Stopped.".
// --shell pipes this app's stdin and stdout to sh in the guest (or to the command after --), logs "Shell exited
// with code N.", then reads one more line itself and prints "app read: <line>". Ctrl+C stops the VM and exits 0
// (130 while it is still starting).
using System.Globalization;
using MicroVM;

string? logPath = null;
string? runtime = null;
string? tempDiskFolder = null;
bool shell = false;
List<PortForward> ports = [];
string? image = null;
List<string>? command = null;
Queue<string> rest = new(args);
while (rest.TryDequeue(out string? arg))
{
    switch (arg)
    {
        case "--log":
            logPath = rest.Dequeue();
            break;
        case "--runtime":
            runtime = rest.Dequeue();
            break;
        case "--temp-disk":
            tempDiskFolder = rest.Dequeue();
            break;
        case "--shell":
            shell = true;
            break;
        case "--port":
            string[] pair = rest.Dequeue().Split(':');
            ports.Add(
                new(
                    int.Parse(pair[0], CultureInfo.InvariantCulture),
                    int.Parse(pair[1], CultureInfo.InvariantCulture)
                )
            );
            break;
        case "--":
            command = [.. rest];
            rest.Clear();
            break;
        default:
            image = arg;
            break;
    }
}
if (image is null)
{
    Console.Error.WriteLine(
        "usage: vm-app [--log FILE] [--port HOST:GUEST] [--runtime DIR] [--temp-disk DIR] [--shell] <image> [-- command...]"
    );
    return 2;
}

void Status(string line)
{
    Console.Error.WriteLine(line);
    if (logPath is not null)
        File.AppendAllText(logPath, line + Environment.NewLine);
}

using CancellationTokenSource stop = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // keep running until the VM is down
    Status("Ctrl+C: stopping the VM...");
    stop.Cancel();
};

await using TempDisk? tempDisk = tempDiskFolder is null
    ? null
    : await TempDisk.CreateAsync(1L << 30, tempDiskFolder, stop.Token);
LinuxVm vm;
try
{
    vm = await LinuxVm.StartAsync(
        new LinuxVmOptions
        {
            Image = image,
            Command = shell ? null : command,
            StartMainProcess = !shell,
            RuntimeDirectory = runtime,
            Network = new() { Ports = ports },
            TempDisk = tempDisk,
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
    return 1;
}

int exitCode = 0;
await using (vm)
{
    try
    {
        foreach (PortForward port in ports)
            await vm.ExecAsync(
                [
                    "sh",
                    "-c",
                    $"until netstat -ltn | grep -q ':{port.GuestPort} '; do sleep 0.05; done",
                ],
                stop.Token
            );
        Status("Ready.");
        if (shell)
        {
            exitCode = await vm.RunInteractiveAsync(command ?? ["sh"], stop.Token);
            Status($"Shell exited with code {exitCode}.");
            // What the session left of stdin is the app's again: nothing may still be reading it.
            Console.WriteLine($"app read: {await Console.In.ReadLineAsync(stop.Token)}");
        }
        else if (vm.MainProcess is { } main)
        {
            Task stdout = main.StandardOutput.CopyToAsync(Console.OpenStandardOutput(), stop.Token);
            Task stderr = main.StandardError.CopyToAsync(Console.OpenStandardError(), stop.Token);
            exitCode = await main.WaitForExitAsync(stop.Token);
            await Task.WhenAll(stdout, stderr);
            Status($"The main process exited with code {exitCode}.");
        }
        else
            await new TaskCompletionSource().Task.WaitAsync(stop.Token);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    await vm.StopAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    Status("Stopped.");
}
return exitCode;
