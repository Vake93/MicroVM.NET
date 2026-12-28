#:project ../src/MicroVM/MicroVM.csproj
// Previews a static website: nginx in a VM serves a folder from this machine at http://127.0.0.1:8080/.
//
//   dotnet run samples/serve.cs -- ./site
//   dotnet run samples/serve.cs -- ./site --port 9000
//
// The folder is shared read-only, so nothing in the VM can change your files, and the VM has no outbound network, not even DNS:
// only the forwarded port reaches it. Edits to the folder show on the next reload. Ctrl+C stops the VM.

using System.Globalization;
using MicroVM;

string folder = ".";
ushort port = 8080;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] != "--port")
        folder = args[i];
    else if (
        ++i == args.Length
        || !ushort.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out port)
    )
    {
        Console.Error.WriteLine("usage: serve [folder] [--port 0-65535]");
        return 2;
    }
}
folder = Path.GetFullPath(folder);
if (!Directory.Exists(folder))
{
    Console.Error.WriteLine($"error: {folder} is not a folder.");
    return 2;
}

using CancellationTokenSource stop = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

LinuxVmOptions options = new()
{
    Image = "nginx:alpine",
    Shares = { new Share(folder, "/usr/share/nginx/html") { ReadOnly = true } },
    Network = new()
    {
        Access = NetworkAccess.None, // nginx needs nothing from outside the VM
        Ports = { new PortForward(HostPort: port, GuestPort: 80) }, // 127.0.0.1 only: no firewall prompt
    },
};

try
{
    await using LinuxVm vm = await LinuxVm.StartAsync(options, stop.Token);
    Console.WriteLine(
        $"Serving {folder} at http://127.0.0.1:{vm.Ports[0].HostPort}/ (Ctrl+C stops)"
    );
    await Task.Delay(Timeout.Infinite, stop.Token);
}
catch (LinuxVmException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.WriteLine("Stopped.");
}
return 0;
