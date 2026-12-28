#:project ../src/MicroVM/MicroVM.csproj
// Uses HttpClient with a web server in a VM that has no network and no forwarded port: LinuxVm.ConnectAsync reaches the
// server through the agent, also when it listens only on the guest's 127.0.0.1.
//
//   dotnet run samples/http-client.cs

using System.Net.Sockets;
using MicroVM;

using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));

await using LinuxVm vm = await LinuxVm.StartAsync(
    new LinuxVmOptions { Image = "nginx:alpine", Network = null },
    timeout.Token
);

using HttpClient http = new(
    new SocketsHttpHandler
    {
        UseProxy = false, // or the callback gets the port of a proxy set on this machine
        ConnectCallback = async (context, ct) =>
            await ConnectWhenReadyAsync(vm, context.DnsEndPoint.Port, ct),
    }
);

// The URL's port is the guest's. Its host name only ends up in the Host header.
using HttpResponseMessage response = await http.GetAsync("http://localhost:80/", timeout.Token);
Console.WriteLine($"{(int)response.StatusCode} {response.ReasonPhrase}");
Console.WriteLine(await response.Content.ReadAsStringAsync(timeout.Token));

// The VM is up when StartAsync returns, but nginx may still be starting: until it listens, the guest refuses connections.
static async Task<Stream> ConnectWhenReadyAsync(LinuxVm vm, int guestPort, CancellationToken ct)
{
    while (true)
    {
        try
        {
            return await vm.ConnectAsync(guestPort, ct);
        }
        catch (LinuxVmException e)
            when (e.InnerException
                    is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
            )
        {
            await Task.Delay(50, ct);
        }
    }
}
