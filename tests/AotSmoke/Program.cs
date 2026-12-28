// Native AOT smoke test: pull and boot nginx:alpine, run a command through the agent, serve a read-only share on
// a forwarded port, stop. Exit code 0 when all of it worked. See AotSmoke.csproj.
using MicroVM;

using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
CancellationToken ct = timeout.Token;

HostCapabilities caps = LinuxVm.GetCapabilities();
Console.WriteLine($"CanRun={caps.CanRun} Reason={caps.Reason}");
if (!caps.CanRun)
    return 2;

string site = Path.Combine(Path.GetTempPath(), $"microvm-aot-{Environment.ProcessId}");
Directory.CreateDirectory(site);
try
{
    File.WriteAllText(Path.Combine(site, "index.html"), "hello from native aot\n");

    await using LinuxVm vm = await LinuxVm.StartAsync(
        new()
        {
            Image = "docker.io/library/nginx:alpine",
            Network = new() { Ports = { new(HostPort: 0, GuestPort: 80) } },
            Shares = { new(site, "/usr/share/nginx/html") { ReadOnly = true } },
        },
        ct
    );

    ExecResult uname = await vm.ExecAsync(["uname", "-a"], ct);
    Console.WriteLine($"uname: {uname.StandardOutput.Trim()} (exit {uname.ExitCode})");

    int port = vm.Ports[0].HostPort;
    using HttpClient http = new();
    string body = "";
    for (int i = 0; i < 50 && body.Length == 0; i++)
    {
        try
        {
            body = await http.GetStringAsync($"http://127.0.0.1:{port}/", ct);
        }
        catch (HttpRequestException)
        {
            await Task.Delay(200, ct);
        }
    }
    Console.WriteLine($"http://127.0.0.1:{port}/ -> {body.Trim()}");

    await vm.StopAsync(cancellationToken: ct);
    Console.WriteLine($"state: {vm.State}");
    return body.Contains("hello from native aot") && uname.ExitCode == 0 ? 0 : 1;
}
finally
{
    Directory.Delete(site, recursive: true);
}
