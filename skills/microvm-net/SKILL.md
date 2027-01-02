---
name: microvm-net
description: Use the MicroVM.NET NuGet package to run Docker/OCI images as small Linux VMs from C#, without Docker. Covers setup, starting a VM, running commands, ports, files, shared folders, host commands, throwaway databases for integration tests, CI and errors. Use when a .NET project references MicroVM.NET or uses LinuxVm, or when a .NET app or test needs a Linux container, a Linux tool or a temporary database or service without Docker or Testcontainers.
---

# MicroVM.NET

`LinuxVm.StartAsync` downloads an image, boots it in its own Linux VM and returns an object to run commands, reach ports
and copy files. Disposing it ends the VM. The namespace is `MicroVM`; the package is `MicroVM.NET`.

## Check that it fits

- **Security:** each image runs in a VM of its own, with its own kernel. The VMM outside it runs with the app's rights, and
  there has been no outside security review. The security page (link at the end) says what is protected and what isn't.
- **.NET 10 or newer**, on one of these hosts: Windows 11 x64, Linux x64 or arm64 (glibc 2.34+ and OpenSSL 3, so not
  Alpine), or macOS 13+ on Apple silicon.
- **Images must match the host's CPU:** `linux/amd64` on x64, `linux/arm64` on arm64.
- **A hypervisor must be on.** `LinuxVm.GetCapabilities()` returns `CanRun` and, if false, a `Reason` that says how to fix
  it. Turning it on needs admin rights and, on Windows, a restart: give the user the command, don't run it yourself.
  - Windows, elevated PowerShell: `Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -All`
  - Linux: `sudo usermod -aG kvm $USER`, then log in again
  - macOS: nothing to turn on

## Install

```sh
dotnet add package MicroVM.NET
```

This is the only package to add: the VMM, kernel and guest agent come with it. In a single-file app, write
`#:package MicroVM.NET@1.*` instead.

For exact signatures, read the XML documentation of the installed version rather than guessing:
`<NuGet packages folder>/microvm.net/<version>/lib/net10.0/MicroVM.xml` (`dotnet nuget locals global-packages --list`
prints the folder).

## Choose the options

| Task | Options |
|---|---|
| A server or database: the image's own process | the default, plus `Ports` or `ConnectAsync` |
| Tools, scripts, builds: only your own commands | `StartMainProcess = false` |
| No network needed | `Network = null` |
| Only forwarded ports, nothing outgoing | `Network = new() { Access = NetworkAccess.None, Ports = { ... } }` |
| The guest calls a server on this machine | `Access = NetworkAccess.Local`, then `host.vm.internal:PORT` in the guest |
| The guest needs data or actions from your app | `HostCommands`, which need no network |
| Large builds or data | `MemoryMb`, or a `TempDisk` |

Give the guest no more than it needs. By default it reaches the internet, but not the LAN or this machine. Defaults for
size: 1 CPU, 512 MB.

## Run a tool or a script

```csharp
using MicroVM;

await using LinuxVm vm = await LinuxVm.StartAsync(new()
{
    Image = "python:3-alpine",
    StartMainProcess = false,
    Network = null,
}, cancellationToken);

await vm.WriteFileAsync("/work/main.py", File.ReadAllBytes("main.py"), cancellationToken: cancellationToken);

// From here, so that downloading the image doesn't use up the time.
using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
limit.CancelAfter(TimeSpan.FromSeconds(60));
ExecResult result = await vm.ExecAsync(["python3", "/work/main.py"], limit.Token);
if (result.ExitCode != 0)
    throw new InvalidOperationException($"The script failed ({result.ExitCode}): {GuestText.Clean(result.StandardError)}");

byte[] output = await vm.ReadFileAsync("/work/result.json", cancellationToken);
```

## Run a server or database

`StartAsync` returns when the main process has been launched, not when it accepts requests, so wait for the port.
**Don't test the forwarded port for this:** it accepts connections even while nothing listens in the guest. `ConnectAsync`
asks the guest itself:

```csharp
using System.Net.Sockets;
using MicroVM;

public sealed class PostgresVm : IAsyncDisposable
{
    private const int GuestPort = 5432;
    private readonly LinuxVm _vm;

    private PostgresVm(LinuxVm vm) => _vm = vm;

    public string ConnectionString =>
        $"Host=127.0.0.1;Port={_vm.Ports[0].HostPort};Username=postgres;Password=test";

    public static async Task<PostgresVm> StartAsync(CancellationToken cancellationToken)
    {
        LinuxVm vm = await LinuxVm.StartAsync(new()
        {
            Image = "postgres:17-alpine",
            Environment = { ["POSTGRES_PASSWORD"] = "test" },
            Network = new()
            {
                Access = NetworkAccess.None,
                Ports = { new(HostPort: 0, GuestPort: GuestPort) }, // 0 = any free port on 127.0.0.1
            },
        }, cancellationToken);
        try
        {
            await WaitForPortAsync(vm, GuestPort, cancellationToken);
            return new PostgresVm(vm);
        }
        catch
        {
            await vm.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => _vm.DisposeAsync();

    private static async Task WaitForPortAsync(ILinuxVm vm, int guestPort, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await using VmConnection connection = await vm.ConnectAsync(guestPort, cancellationToken);
                return;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }
}
```

- Always pass a token with a time limit: a server that exits at once never opens its port. The VM keeps running when the
  main process ends, so look at `vm.MainProcess`: `WaitForExitAsync` has the exit code and `StandardError` the reason.
- Use host port 0 and read `vm.Ports`. Fixed ports clash when tests run in parallel.
- Forwarded ports are IPv4 only: connect to `127.0.0.1`, not `::1` or `localhost`, which costs .NET 2 s for each new
  connection on Windows.
- For a forwarded port the server must listen on `0.0.0.0` in the guest. `ConnectAsync` also reaches one on `127.0.0.1`.
- `Command` replaces the image's Cmd and keeps its Entrypoint, as the arguments after the image in `docker run` do.
  `Entrypoint` replaces both.

`HttpClient` works without any port or network:

```csharp
using HttpClient http = new(new SocketsHttpHandler
{
    UseProxy = false, // or the callback gets the port of a proxy set on this machine
    ConnectCallback = async (context, token) => await vm.ConnectAsync(context.DnsEndPoint.Port, token),
});
string page = await http.GetStringAsync("http://localhost:80/", cancellationToken); // the port in the guest
```

## Integration tests

- Start one VM per test class or collection in the test framework's async fixture (`IAsyncLifetime` in xUnit,
  `[OneTimeSetUp]` in NUnit, `[ClassInitialize]` in MSTest), not one per test. Calls on one VM can run at the same time.
- Where `LinuxVm.GetCapabilities().CanRun` is false, skip the test with the `Reason`; don't let it pass.
- The first run downloads the image, so allow minutes for it. Later runs use a cache. To pin an image, name it by digest:
  `postgres@sha256:...`.
- For unit tests, let your classes take `ILinuxVm` and give them a fake. In a mock, set up `ExecAsync` with all three
  parameters: the form with only a token is an extension method.
- On GitHub Actions, `ubuntu-latest` has KVM, but the runner's user needs access to it. The hosted macOS runners can't
  run VMs. Add this step before the tests:

  ```yaml
  - name: Allow KVM
    run: |
      echo 'KERNEL=="kvm", GROUP="kvm", MODE="0666", OPTIONS+="static_node=kvm"' | sudo tee /etc/udev/rules.d/99-kvm4all.rules
      sudo udevadm control --reload-rules
      sudo udevadm trigger --name-match=kvm
  ```

## Let the guest call the app

Each host command is a function of the app that any program in the guest runs like an ordinary command:

```csharp
HostCommands =
{
    { "get-price", "Prints a price. Usage: get-price ITEM", async (call, ct) =>
        {
            if (call.Arguments is not [string item])
                throw new HostCommandException("Usage: get-price ITEM", exitCode: 2);
            return await prices.FindAsync(item, ct);
        }
    },
    { "save-result", async (call, ct) => { await store.SaveAsync(await call.ReadInputAsync(ct), ct); } },
}
```

Text that the function returns goes to standard output, a number is the exit code, and nothing means success. Every process
in the guest can run every command, with any arguments. The guest sees the message of a `HostCommandException`, but not of
other exceptions. `--help` prints the description.

## Share folders

```csharp
Shares =
{
    new("./src", "/src") { ReadOnly = true },
    new("./out", "/out"),
}
```

The host folder must exist. Shares are slow with many small files: for a build, copy to a folder in the guest
(`cp -r /src /work`), build there and copy the result to `/out`. File watchers in the guest must poll. Device files can't
be created in a share, so don't unpack a root file system there.

## Common mistakes

- **Shell syntax without a shell.** A command is a list of arguments, so `["echo", "$HOME", "|", "cat"]` prints exactly
  that. Use `["sh", "-c", "..."]` for pipes, variables and globs, and never put untrusted text into that string.
- **Expecting an exception for a failed command.** Any exit code is a result: check `ExitCode`. Only a command that can't
  be started throws (`ProcessStartException`).
- **No time limit.** Commands have none of their own. Cancelling the token kills the command.
- **`ExecAsync` for large output or for input.** It captures up to 16 MiB of each stream and gives no input. Use
  `StartProcessAsync` for more, and read `StandardOutput` and `StandardError` at the same time: a process waits once 1 MiB
  is unread. Dispose `StandardInput` to end the input. The main process never waits; its unread output is discarded.
- **Forgetting to dispose.** Use `await using`. VMs keep the memory they have used until they stop.
- **Expecting files to survive.** What the guest writes is lost with the VM. Use a share or `ReadFileAsync`.
- **`ReadFileAsync` for a large file.** From version 1.2.0, reading into memory stops at 64 MiB with a `LinuxVmException`.
  Pass `maxBytes:` for another limit, or read into a stream.
- **Expecting the image cache to be cleaned up.** Nothing is deleted from it. From version 1.2.0,
  `ImageCacheDirectory = path` gives the app a cache of its own, which it cleans up by deleting the whole folder while no
  VM uses it. Don't delete single files in it, and don't let others write to it.
- **Filling the memory.** Files written outside shares are kept in the guest's memory, and `/` and `/tmp` can each take
  half of it. Raise `MemoryMb`, or use a disk of 64 MiB to 8 TiB, created before the VM so that it is disposed after it:

  ```csharp
  await using TempDisk disk = await TempDisk.CreateAsync(sizeBytes: 20L << 30, cancellationToken: cancellationToken);
  await using LinuxVm vm = await LinuxVm.StartAsync(new() { Image = "debian", TempDisk = disk }, cancellationToken);
  ```

- **Expecting `docker login` to count.** For a private image set `RegistryCredentials = new("ghcr.io", user, token)`, with
  the token from the app's secret store.
- **Expecting a moved tag to be noticed.** A cached image is used without asking the registry. Set
  `Pull = PullPolicy.Always` for that. It still starts the cached image while the registry is unavailable.
- **Printing guest output as it is.** It can hold terminal escape sequences: use `GuestText.Clean`.

## Errors

| Exception | Meaning |
|---|---|
| `HostNotSupportedException` | This machine can't run VMs. The message says how to fix it |
| `ImageException` | The image wasn't found, couldn't be downloaded or is malformed |
| `ProcessStartException` | A command or the main process can't be started. `ExitCode` is 125 to 127, as with `docker run` |
| `VmFailedException` | The VM didn't start in time or went down. Log `CleanConsoleTail` |
| `LinuxVmException` | The base class of those above, and anything else, such as a host port in use |
| `ArgumentException` | A wrong option |
| `InvalidOperationException` | The VM was stopped, or the process has exited |
| `FileNotFoundException`, `UnauthorizedAccessException` | From `ReadFileAsync` and `WriteFileAsync`, about a file in the guest |
| `SocketException` | `ConnectAsync` could not connect |

If a VM doesn't start, set `KernelArguments = ["loglevel=7"]` and read `CleanConsoleTail`.

## Show a download

The first start of an image downloads it, which can take minutes. With version 1.1.0 or newer, `StartAsync` reports how
far it is:

```csharp
await using LinuxVm vm = await LinuxVm.StartAsync(options, p => Console.WriteLine($"{p.Stage} {p.Percent}"), cancellationToken);
```

`Percent` is that of the stage, and null for stages that can't be measured. The start waits for each call, so return
quickly and don't pass an `async` lambda. An `IProgress<VmStartProgress>` can be passed as `progress.Report`.

## More

Read these when the above doesn't cover the task. They describe the newest source, which can be ahead of the package.

- Guide, with every option: https://raw.githubusercontent.com/Vake93/MicroVM.NET/main/docs/guide.md
- Security: https://raw.githubusercontent.com/Vake93/MicroVM.NET/main/docs/security.md
- Complete samples: https://github.com/Vake93/MicroVM.NET/tree/main/samples
