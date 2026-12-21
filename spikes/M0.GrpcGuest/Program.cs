// M0.7 guest: gRPC echo served by Kestrel over vsock. Throwaway code.
// Usage: grpc-echo [port]
using System.Diagnostics;
using Grpc.Core;
using M0.Echo;
using M0.GrpcGuest;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var started = Stopwatch.StartNew();
uint port = args.Length > 0 ? uint.Parse(args[0]) : 1024;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddGrpc();
builder.Services.AddSingleton<IConnectionListenerFactory, VsockListenerFactory>();
builder.WebHost.ConfigureKestrel(k =>
    k.Listen(new VsockEndPoint(port), o => o.Protocols = HttpProtocols.Http2)
);

var app = builder.Build();
app.MapGrpcService<EchoService>();
await app.StartAsync();
Console.WriteLine($"grpc-echo listening on vsock {port} after {started.ElapsedMilliseconds} ms");
await app.WaitForShutdownAsync();

sealed class EchoService : Echo.EchoBase
{
    public override Task<Msg> Say(Msg request, ServerCallContext context) =>
        Task.FromResult(new Msg { Text = "echo: " + request.Text, Data = request.Data });

    public override async Task Chat(
        IAsyncStreamReader<Msg> requests,
        IServerStreamWriter<Msg> responses,
        ServerCallContext context
    )
    {
        await foreach (var m in requests.ReadAllAsync(context.CancellationToken))
            await responses.WriteAsync(m, context.CancellationToken);
    }
}
