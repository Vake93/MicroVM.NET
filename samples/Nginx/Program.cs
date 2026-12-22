// Serves nginx from a VM on http://127.0.0.1:8080/, reachable from this machine only.
//   Nginx [--port N] [--log file]
// Ctrl+C stops the VM cleanly.
using System.Globalization;
using MicroVM;

int port = 8080;
string? logPath = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port":
            port = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--log":
            logPath = args[++i]; // status lines also go to this file (used by the VM tests)
            break;
        default:
            Console.Error.WriteLine("usage: Nginx [--port N] [--log file]");
            return 2;
    }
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

LinuxVm vm;
try
{
    vm = await LinuxVm.StartAsync(
        new LinuxVmOptions
        {
            Image = "docker.io/library/nginx:alpine",
            Cpus = 2,
            MemoryMb = 1024,
            // Binds 127.0.0.1 by default: not reachable from other machines, and no firewall prompt.
            Network = new() { Ports = { new(Host: port, Guest: 80) } },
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

await using (vm)
{
    PortForward forward = vm.Ports[0];
    Status($"Serving http://{forward.HostAddress}:{forward.Host}/ (Ctrl+C stops)");
    try
    {
        // Inside the try: Ctrl+C can come while this runs (the page already answers), and must still stop cleanly.
        ExecResult nginx = await vm.ExecAsync(["nginx", "-v"], stop.Token);
        Status(nginx.StdErr.Trim());
        VmProcess? main = vm.MainProcess;
        if (main is null)
            await Task.Delay(Timeout.Infinite, stop.Token);
        else
            Status($"nginx exited with code {await main.WaitForExitAsync(stop.Token)}.");
    }
    catch (OperationCanceledException) { }
    await vm.StopAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
    Status("Stopped.");
}
return 0;
