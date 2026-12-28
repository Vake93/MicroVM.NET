#:project ../src/MicroVM/MicroVM.csproj
#:package StackExchange.Redis@3.6.0
#:property ManagePackageVersionsCentrally=false
// Uses Redis as a throwaway dependency, the way an integration test would, without Docker: start redis:alpine in a
// VM, use it, then throw the VM away.
//
//   dotnet run samples/redis.cs

using MicroVM;
using StackExchange.Redis;

using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));

await using LinuxVm vm = await LinuxVm.StartAsync(
    new LinuxVmOptions
    {
        Image = "redis:alpine",
        Network = new()
        {
            Access = NetworkAccess.None, // redis needs nothing from outside the VM
            Ports = { new PortForward(HostPort: 0, GuestPort: 6379) }, // 0: any free port on 127.0.0.1
        },
    },
    timeout.Token
);
string endpoint = $"127.0.0.1:{vm.Ports[0].HostPort}";
Console.WriteLine($"Redis is on {endpoint}");

// The VM is up when StartAsync returns, but redis may still be starting: the client retries until it answers.
await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(
    new ConfigurationOptions
    {
        EndPoints = { endpoint },
        AbortOnConnectFail = false,
        ConnectTimeout = 30_000,
    }
);
IDatabase db = redis.GetDatabase();
await db.PingAsync();

await db.StringSetAsync("greeting", "hello from the host");
Console.WriteLine($"greeting = {await db.StringGetAsync("greeting")}");
Console.WriteLine($"visits   = {await db.StringIncrementAsync("visits")}");
