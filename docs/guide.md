# Guide

How to use MicroVM.NET, by task. For what happens underneath, see [How it works](how-it-works.md).

- [Start and stop a VM](#start-and-stop-a-vm)
- [Images](#images)
- [Run commands](#run-commands)
- [Read and write files](#read-and-write-files)
- [Let the guest call your app](#let-the-guest-call-your-app)
- [Interactive terminals](#interactive-terminals)
- [Networking](#networking)
- [Shared folders](#shared-folders)
- [Temporary disks](#temporary-disks)
- [CPU, memory and speed](#cpu-memory-and-speed)
- [Nested virtualization](#nested-virtualization)
- [Metrics](#metrics)
- [Test your code without a VM](#test-your-code-without-a-vm)
- [Differences from Docker](#differences-from-docker)
- [Errors and troubleshooting](#errors-and-troubleshooting)

## Start and stop a VM

```csharp
await using LinuxVm vm = await LinuxVm.StartAsync(new()
{
    Image = "redis:alpine",
    Cpus = 2,
    MemoryMb = 1024,
}, cancellationToken);
```

`StartAsync` returns when the VM is up and the image's main process has been launched. It doesn't wait for the program
to be ready: a database may need another moment before it accepts connections, so retry the first one.

| Option | Default | Meaning |
|---|---|---|
| `Image` | required | Image name, or `ImageRef.FromArchive(path)` |
| `Pull` | `IfMissing` | When to ask the registry for a newer image |
| `RegistryCredentials` | `null` | The login for a [private image](#private-images). `null` pulls anonymously |
| `ImageCacheDirectory` | `null` | A folder of your choice for the [image cache](#images). `null` uses the one all your apps share |
| `Cpus` | 1 | Virtual CPUs: at most 64, or 512 on arm64. It may be more than your machine has |
| `MemoryMb` | 512 | Guest memory: at least 128, at most what your machine has |
| `Command` | `null` | The [main process](#the-main-process)'s arguments, as after the image in `docker run`. `null` = the image's |
| `Entrypoint` | `null` | Replaces the image's entrypoint, as `docker run --entrypoint` does. `[]` removes it |
| `StartMainProcess` | `true` | `false` boots the VM without running the image's own process |
| `Environment`, `WorkingDirectory`, `User` | the image's | For the main process, and the defaults for later commands |
| `Network` | on, `Public` | `null` gives a VM without a network device |
| `Shares` | none | Host folders to share |
| `HostCommands` | none | [Functions of your app](#let-the-guest-call-your-app) that the guest can run as commands |
| `TempDisk` | `null` | A [temporary disk](#temporary-disks) for the files the guest writes. `null` keeps them in its memory |
| `NestedVirtualization` | `false` | `/dev/kvm` in the guest |
| `StartTimeout` | 60 s | From boot to the main process. Downloading and converting the image isn't counted |
| `RuntimeDirectory` | `null` | A folder with your own `openvmm`, kernel and `init` |
| `KernelArguments` | none | Extra kernel arguments, for debugging |

`StopAsync` sends SIGTERM to every process in the guest, waits up to 10 seconds (or the grace period you give), kills
what is left and powers off. Disposing does the same with a 2-second grace period. If your app crashes or is killed,
its VMs stop too.

`vm.State` is `Running`, `Stopped`, or `Crashed` when the VM went down without being asked to, which includes a
`poweroff -f` run inside it. Plain `poweroff` does nothing in Alpine: it asks an init system that isn't there.

### Follow a start

The first start of an image can take a while, because it downloads the image. Pass a function to show how far it is:

```csharp
await using LinuxVm vm = await LinuxVm.StartAsync(options, p => Console.WriteLine($"{p.Stage} {p.Percent}"));
```

| `Stage` | What happens | `Percent` |
|---|---|---|
| `ResolvingImage` | Checks the host and finds out what the image consists of | |
| `DownloadingImage` | Downloads the layers that aren't cached. `DownloadedBytes` and `DownloadBytes` have the numbers | 0 to 100 |
| `PreparingDisk` | Unpacks the layers and makes a disk of them | 0 to 100 |
| `Booting` | Starts the VM, its kernel, network and shares | |
| `StartingMainProcess` | Starts the image's main process | |
| `Running` | The last report, just before `StartAsync` returns. The program may still need a moment to be ready | |

- `Percent` is that of the stage, not of the whole start. It is `null` for a stage that can't be measured; those take
  well under a second, unless the registry is slow to answer.
- Stages with nothing to do are left out. An image that was used before goes from `ResolvingImage` to `Booting`.
- If the start fails, `StartAsync` throws as always. The last report tells how far it came.
- The function is called on any thread, and the start waits for it. Return quickly, don't use an `async` lambda, and
  don't let it throw: that ends the start. In an app with a user interface, create a `Progress<VmStartProgress>` on the UI
  thread, keep it as an `IProgress<VmStartProgress>` and pass its `Report` method: `StartAsync(options, progress.Report)`.

[run.cs](../samples/run.cs) shows a download in one line of the terminal.

### The main process

What runs is the image's entrypoint followed by its command, and the options replace either one, as in Docker:

| Docker | Options |
|---|---|
| `docker run redis:alpine` | none |
| `docker run redis:alpine redis-server --appendonly yes` | `Command = ["redis-server", "--appendonly", "yes"]` |
| `docker run --entrypoint sh redis:alpine -c "..."` | `Entrypoint = ["sh"], Command = ["-c", "..."]` |

- `Command` keeps the image's entrypoint. Many images prepare things there, such as creating a database or switching to
  another user.
- `Entrypoint` also drops the image's own command. It's a list, so it can hold arguments too: `["sh", "-c", "..."]`.
- An image whose entrypoint is a program, such as `pandoc`, passes `Command` to that program as arguments. To run
  something else, set `Entrypoint`.
- With `StartMainProcess = false`, the VM only runs what you start in it. That suits scripts, tools and shells.

`docker image inspect --format '{{json .Config.Entrypoint}}' redis:alpine` shows an image's entrypoint. `ExecAsync` and
the other calls that run a command never use it.

The main process is `vm.MainProcess`. When it exits the VM keeps running, so you can still inspect it. Its standard input
stays open until you close it, so a program that reads its input, such as the shell that plain `alpine` starts, waits
instead of ending. To close it, dispose the main process's `StandardInput`.

## Images

Names work as in Docker: `redis` means `docker.io/library/redis:latest`.

```csharp
Image = "ghcr.io/owner/tool:1.2"                 // another registry
Image = "alpine@sha256:..."                      // pinned: always the same image
Image = ImageRef.FromArchive("image.tar")        // from `docker save`, or an OCI archive
```

An archive must be an uncompressed tar file and, for `docker save`, hold exactly one image.

`PullPolicy.IfMissing` uses the cached image without asking the registry, even if the tag has moved since, and so
works offline. `PullPolicy.Always` asks on every start and downloads only if something changed:

- If the registry can't be reached, limits requests (429) or has an error of its own (5xx), the cached image starts, with
  a `Trace` warning.
- If the registry refuses access or no longer has the tag, the start fails.
- It makes no difference for archives, nor for a cached image named by digest.

**The cache** is `%LOCALAPPDATA%\microvm` on Windows, `~/.local/share/microvm` (or under `$XDG_DATA_HOME`) on Linux,
and `~/Library/Application Support/microvm` on macOS. Every app you run shares it. Nothing is deleted from it
automatically. To free the space, delete the folder while no VM is running.

To keep images elsewhere, such as on a larger drive or apart from other apps, choose the folder (version 1.2.0 or newer):

```csharp
Image = "redis:alpine",
ImageCacheDirectory = @"D:\my-app\images",
```

- **Cleaning up is your app's job.** Delete the whole folder while no VM uses it, for example when the app starts:
  `Directory.Delete(path, recursive: true)`. The next start creates it again and downloads what it needs. Don't delete
  single files in it.
- Give it a folder of its own, and use the same one for every VM that should share images. Use it from one account only.
- A missing folder is created so that only your account can open it. One that exists keeps its permissions. Don't let
  others write to it: cached images aren't checked again, so they could change what your VMs run.
- [Temporary disks](#temporary-disks) don't go there. They have a `directory` parameter of their own.

An image can have at most 256 layers, 20 GiB of uncompressed data and 2 million files.

### Private images

```csharp
Image = "ghcr.io/owner/private-tool:1.2",
RegistryCredentials = new("ghcr.io", "username", token),
```

The first value is the registry as it appears in image names, or `docker.io` for Docker Hub. The last is a password, or
an access token where the registry uses those. Read it from your app's secret store, not from source code.

- The login is used only for images in that registry. Images from other registries are pulled anonymously.
- It also helps with public images on Docker Hub, where a login raises the pull limit.
- Logins saved by `docker login` are not read.
- A cached image starts without asking the registry, so without a login too. With `PullPolicy.Always` the registry
  checks access on every start, unless it is unavailable or the image is named by digest.

## Run commands

```csharp
ExecResult r = await vm.ExecAsync(["sh", "-c", "cat /etc/os-release"], cancellationToken);
Console.WriteLine($"{r.ExitCode}: {r.StandardOutput}");
```

A command is a list of arguments. No shell is involved unless you start one, as above. A command, its environment,
working directory and user can take up to 1 MiB together; pass larger input in a file or on standard input. `ExecAsync`
closes standard input at once and captures up to 16 MiB each of stdout and stderr; a command that writes more is killed
and the call throws.

There is no default time limit. Cancelling the token kills the command and its process group:

```csharp
using CancellationTokenSource limit = new(TimeSpan.FromSeconds(30));
await vm.ExecAsync(["make", "test"], limit.Token);
```

The user, the directory and the environment are options. The same options can be used for any number of commands:

```csharp
ExecOptions asApp = new() { User = "app", WorkingDirectory = "/src" };
await vm.ExecAsync(["make"], asApp);
await vm.ExecAsync(["make", "test"], asApp, cancellationToken);
```

For long output, input or signals, use `StartProcessAsync`:

```csharp
await using IVmProcess p = await vm.StartProcessAsync(["sort"], new()
{
    WorkingDirectory = "/tmp",
    Environment = { ["LC_ALL"] = "C" },
    User = "nobody",
});
Task output = p.StandardOutput.CopyToAsync(Console.OpenStandardOutput());
Task errors = p.StandardError.CopyToAsync(Console.OpenStandardError());
await p.StandardInput.WriteAsync("b\na\n"u8.ToArray());
await p.StandardInput.DisposeAsync();            // end of input
int exitCode = await p.WaitForExitAsync();
await Task.WhenAll(output, errors);
```

- **Read both output streams.** Each holds 1 MiB unread. When one is full the process waits, and so does
  `WaitForExitAsync`.
- **The main process is different:** it never waits for you. Output that doesn't fit in the buffer is discarded, so
  read it from the start if you need all of it.
- `SignalAsync(15)` signals the process group. `WaitForExitAsync(token)` cancels only the wait; dispose the process to
  kill it.
- Any exit code is a result, not an exception. It is 128 + n for a process killed by signal n.
- Environment values come from the image, then the VM options, then the exec options; later ones win.

A command that can't be started throws `ProcessStartException`, whose message says why:

```
Could not start my-servr: command not found.
Could not start /app/run.sh: it needs /bin/bash, which isn't in the image.
```

`StartAsync` throws it too, if the image's main process can't start. A tool that should end like `docker run` can return
its `ExitCode`: 127 if the command or its interpreter wasn't found, 126 if it can't be executed, 125 if its user,
working directory or terminal couldn't be set up. When a shell can't find a command, that is the shell's own exit code
127, not an exception.

## Read and write files

```csharp
await vm.WriteFileAsync("/etc/app/config.json", File.ReadAllBytes("config.json"));
byte[] report = await vm.ReadFileAsync("/var/log/report.txt");
```

This needs no shell or `cat` in the image. Overloads that take a `Stream` copy files of any size:

```csharp
await using FileStream backup = File.OpenRead("backup.sql");
await vm.WriteFileAsync("/tmp/backup.sql", backup, new()
{
    Owner = "postgres",
    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
});
```

- Reading into memory stops at 64 MiB with a `LinuxVmException`, because the guest decides how long a file is. For another
  limit, pass it: `vm.ReadFileAsync(path, maxBytes: 1024 * 1024)` (version 1.2.0 or newer; before that, the limit was
  2 GB). Reading into a stream has no limit.
- Paths are absolute, and symlinks are followed. Missing folders are created, owned by root.
- Files are read and written as root. A new file is root's with mode 644, unless the options say otherwise. An existing
  file is overwritten in place, and keeps its owner and mode unless the options set them.
- After a failed or cancelled write, the file can hold a part of the content. If a program may be reading it, write to
  another name and rename that with `ExecAsync(["mv", ...])`.
- Reading a file that doesn't exist throws `FileNotFoundException`, also when its folder is missing. A file that the guest
  may not read or write gives an `UnauthorizedAccessException`.
- What you write outside a share uses the guest's memory or its [temporary disk](#temporary-disks). To give the guest a
  whole folder, use a [share](#shared-folders).

## Let the guest call your app

Host commands are functions of your app that programs in the guest run like any other command. A script can ask for data
while it runs, have your app do something, and hand in its result. It needs no network.

```csharp
await using LinuxVm vm = await LinuxVm.StartAsync(new()
{
    Image = "python:3-alpine",
    StartMainProcess = false,
    Network = null,
    HostCommands =
    {
        { "get-price", "Prints a price. Usage: get-price ITEM", async (call, ct) =>
            {
                if (call.Arguments is not [string item])
                    throw new HostCommandException("Usage: get-price ITEM", exitCode: 2);
                return await prices.FindAsync(item, ct);
            }
        },
        { "notify", async (call, ct) => { await ui.ShowAsync(string.Join(' ', call.Arguments), ct); } },
        { "save-result", async (call, ct) => { await db.SaveAsync(await call.ReadInputAsync(ct), ct); } },
    },
});
```

In the guest, from any language:

```sh
PRICE=$(get-price bolts) || exit 1
./analyse --price "$PRICE" | save-result
notify "done"
```

What the function returns decides what the guest sees:

| The function | The guest sees |
|---|---|
| returns text | That text on standard output, with no line end added, and exit code 0 |
| returns a number | That exit code, from 0 to 255 |
| returns nothing | Exit code 0 |
| throws `HostCommandException("No such item.", exitCode: 2)` | The message on standard error, and that exit code |
| throws anything else | Exit code 1 and a general message. The details stay on the host, as a `Trace` warning |

- **Every process in the guest can run every host command,** with any arguments. For bad ones throw a
  `HostCommandException`, so the script learns what was wrong.
- **The description is optional.** The command prints it for `--help`, so a person or an AI agent can find out how to use
  it. `options.HostCommands` can be enumerated, for example to list the commands in a prompt. Without a description, your
  function gets `--help` like any other argument.
- **Input and output can be streams** of any size: `call.StandardInput`, `StandardOutput` and `StandardError`. What you
  write arrives at once. The command takes nothing from its standard input until you read it, so it can be used inside a
  `while read` loop. `ReadInputAsync` reads all of it as text, up to 16 MiB; use `StandardInput` for more.
- **Your token is cancelled** when the program in the guest is killed, for example with Ctrl+C, and when the VM stops. The
  VM doesn't wait for a function that ignores it.
- **Up to 64 calls run at a time** in one VM; more wait. They run on several threads, and the main process can make some
  before `StartAsync` returns.
- **Names** have up to 64 letters, digits, `-`, `_` and `.`, and start with a letter, a digit or `_`. A shell's own
  commands, such as `test` or `source`, win over yours.
- The commands are in `/run/host/bin`, first on the `PATH` of everything you start. A login shell (`sh -l`) or `sudo` sets
  a `PATH` of its own: use the full path there.
- With host commands, no share can be at `/run`, or at or inside `/run/host`.

A call takes about 1.2 ms. For a complete example, see [host-commands.cs](../samples/host-commands.cs).

## Interactive terminals

```csharp
await using LinuxVm vm = await LinuxVm.StartAsync(new() { Image = "alpine", StartMainProcess = false });
int exitCode = await vm.RunInteractiveAsync(["sh"]);
```

This connects your console to the command, with colours, Ctrl+C and window resizing, like `docker exec -it`. When your
app's input or output is redirected, the streams are piped without a terminal.

To drive a terminal yourself, set `ExecOptions.Terminal` to a size. Everything the program prints then arrives on
`StandardOutput`, and `ResizeTerminalAsync` changes the size. The terminal expects UTF-8 input.

## Networking

```csharp
Network = new()
{
    Access = NetworkAccess.None,
    Ports =
    {
        new(HostPort: 8080, GuestPort: 80),
        new(HostPort: 0, GuestPort: 53) { Protocol = PortProtocol.Udp },   // any free port: read it from vm.Ports
    },
}
```

Forwarded ports listen on `127.0.0.1`, so only your machine can connect. Set `HostAddress = IPAddress.Any` to accept
connections from other machines; Windows may then show a firewall prompt. IPv6 addresses such as `::1` are refused.
So connect to `127.0.0.1` rather than `localhost`: on Windows, .NET tries `::1` first for `localhost`, which makes each new
connection 2 seconds slower.

Forwards are fixed when the VM starts, and a guest port can be forwarded only once per protocol. Inside the guest, the
server must listen on `0.0.0.0`, not only on `127.0.0.1`. For a server that doesn't, use
[`ConnectAsync`](#connect-without-a-forwarded-port).

`Access` sets what the guest can connect to:

| Value | Internet | LAN and this machine | DNS | IPv6 |
|---|---|---|---|---|
| `None` | no | no | no | no |
| `Local` | no | yes | yes | no |
| `Public` (default) | yes | no | yes | no |
| `Full` | yes | yes | yes | yes |

Forwarded ports work with every value. With `Local` and `Full`, the name `host.vm.internal` in the guest leads to your
machine's `127.0.0.1`, so a program in the VM can use a server on your machine at `host.vm.internal:5432`.

`Network = null` leaves out the network device, and forwarded ports with it.
[`ConnectAsync`](#connect-without-a-forwarded-port) works without one.

`Rules` makes exceptions, for an address or a range, IPv4 or IPv6. The first rule that matches decides, and `Access`
decides if none does:

```csharp
Network = new()
{
    Access = NetworkAccess.Public,
    Rules =
    [
        NetworkRule.Allow("192.168.1.50", port: 5432),                      // one database on the LAN
        NetworkRule.Deny("203.0.113.0/24"),                                 // a range, every port
        NetworkRule.Deny("0.0.0.0/0", port: 25, PortProtocol.Tcp),
    ],
}
```

- For a list of the only places the guest may go, combine `Access = NetworkAccess.None` with `Allow` rules. `None` has no
  DNS, so the program must use IP addresses.
- Rules take addresses, not names. They don't affect forwarded ports, DNS or `host.vm.internal`.
- Allowing an IPv6 address needs `Full`.

### Connect without a forwarded port

`ConnectAsync` opens a TCP connection to a server in the guest and gives it to you as a `Stream`:

```csharp
await using VmConnection c = await vm.ConnectAsync(guestPort: 6379);
await c.WriteAsync("PING\r\n"u8.ToArray());
```

It works for any port at any time, also with `Network = null`, and reaches servers that listen only on the guest's
`127.0.0.1` or `::1`. No port opens on your machine, so other programs can't use the connection. UDP isn't supported.

Libraries that accept a stream can use it. For `HttpClient`:

```csharp
using HttpClient http = new(new SocketsHttpHandler
{
    UseProxy = false,   // or the callback gets the port of a proxy set on this machine
    ConnectCallback = async (context, token) => await vm.ConnectAsync(context.DnsEndPoint.Port, token),
});
string page = await http.GetStringAsync("http://localhost:8080/");
```

- If nothing listens on the port yet, it throws a `SocketException` with `SocketError.ConnectionRefused`. While a server
  starts, wait a little and try again.
- `CompleteWritesAsync` tells the server that you have sent everything, for protocols that wait for that. You can still
  read the answer.
- Read what the server sends also while you write: once 1 MiB is unread, writes wait too.
- Once connected, a broken connection is an `IOException`, also when the VM has stopped.

### On a cloud machine

At `169.254.169.254`, clouds give a machine's credentials to any program on it. The guest can't reach that address with
any `Access` value: all of `169.254.0.0/16` needs an `Allow` rule of its own, and `Allow("0.0.0.0/0")` doesn't cover it. If
a program in the VM should use the machine's identity, add `NetworkRule.Allow("169.254.169.254")`.

Some clouds use other addresses too, which are not blocked for you. Deny them where they apply:

| Cloud | Rule | Reachable otherwise with |
|---|---|---|
| Azure | `NetworkRule.Deny("168.63.129.16")` | `Public`, `Full` |
| Alibaba Cloud | `NetworkRule.Deny("100.100.100.200")` | `Local`, `Full` |
| AWS, over IPv6 | `NetworkRule.Deny("fd00:ec2::/32")` | `Full` |
| Google Cloud, over IPv6 | `NetworkRule.Deny("fd20:ce::254")` | `Full` |

### The guest's address

The guest's address is `192.168.127.2`. If that range clashes with a network you use, set `Network.Cidr`.

## Shared folders

```csharp
Shares =
{
    new("./src", "/src") { ReadOnly = true },
    new("./out", "/out"),
}
```

The host folder must exist. The folder in the guest is created if needed. Changes on either side show at once on the
other, but file-change notifications don't cross: set file watchers in the guest to poll.

The guest can't create device files in a share, not even as root: `mknod` fails with "Operation not permitted". Unpack a
root file system that contains them to a folder outside the shares. (On Windows and Linux hosts the one exception is
character device 0:0, which overlayfs uses to mark deleted files.)

**On Windows**

- Only local drives can be shared: no network paths or mapped network drives.
- On NTFS, `chmod` and `chown` in the guest are stored as extended attributes on your files. On other file systems
  they have no effect, every file shows as mode 777 owned by root, and symlinks can't be created.
- NTFS ignores case, so `Readme` and `README` are the same file.
- Windows programs can't follow symlinks made in the guest.
- A file that a Windows program holds open without sharing gives "Permission denied" in the guest.

**On Linux**

- Modes and owners are those of the host's files, as with `docker run -v`. Files the guest creates belong to you.
- `chown` to another user fails unless your app may change owners (root or `CAP_CHOWN`).
- Host programs follow symlinks the guest creates. See [Security](security.md#shared-folders).

**On macOS**

- As on Linux, modes and owners are those of the host's files, and `chown` to another user fails. The guest sees your
  Mac's user and group ids (501 and up).
- New files take the folder's group, not yours, as macOS does for its own programs.
- APFS ignores case by default, so `Readme` and `README` are the same file. It also treats the composed and decomposed
  forms of a name such as `café` as one.
- On exFAT and FAT drives symlinks can't be created, as on Windows.
- Host programs follow symlinks the guest creates. See [Security](security.md#shared-folders).

## Temporary disks

What a guest writes outside a share is kept in its memory. For more than fits there, give the VM a temporary disk:

```csharp
await using TempDisk disk = await TempDisk.CreateAsync(sizeBytes: 20L << 30);   // 20 GB
await using LinuxVm vm = await LinuxVm.StartAsync(new() { Image = "debian", TempDisk = disk });
```

`/` and `/tmp` are then on the disk, which is a file on your machine. `/dev/shm` stays in memory. The size is from
64 MiB to 8 TiB. Create the disk before the VM, as here, so that it is disposed after it.

- **The file takes up what the guest has written,** not the full size, and it doesn't shrink when the guest deletes files.
- **Make sure your drive has room.** If it fills up, the guest finds out too late: the file being written can be damaged
  without an error in the program that wrote it. After that, the disk becomes read-only.
- **It goes in the library's data folder,** or in the one you pass as `directory`. exFAT and FAT drives don't work, nor do
  Windows folders seen from WSL (`/mnt/c`) or HFS+ drives on a Mac.
- **It is deleted when you dispose it,** or when your app ends in any other way. If a VM is still using it, that happens
  once the VM has stopped. Only a power cut or a crash of Windows can leave a `microvm-*.img` file behind; delete it
  yourself. On Linux and macOS the file has no name, so nothing is left behind.
- **On Linux, your app must allow other programs of yours to open its files.** An app with file capabilities (`setcap`)
  doesn't, and gets an error.

One VM at a time can use a disk; starting a second one throws `InvalidOperationException`. After the first VM has
stopped, the next one finds its files, including those in `/tmp`. Three things to know when you use a disk again:

- **With another image,** files the first VM changed hide the new image's. If the first one installed packages, for
  example, the second sees the first one's package database.
- **After a crash, a failed start or a guest that didn't power off in time,** the file system may be damaged, because it
  has no journal. Create a new disk instead.
- **A full disk** can't start another VM, because the start itself writes a few small files.

## CPU, memory and speed

- **Many small files in a share are slow,** because every open goes to the host. For a build, copy the sources into the
  guest first (`cp -r /src /work`), build there, and copy the results back.
- **Memory isn't given back.** A VM keeps what it has touched until it stops, even if the guest frees it. Don't leave
  idle VMs running.
- **Files written outside a share use the guest's memory.** `/`, `/tmp` and `/dev/shm` can each grow to half of
  `MemoryMb`. Filling two of them can use up the guest's memory, and the VM then fails. For big builds, raise it or use a
  [temporary disk](#temporary-disks).
- **Kernel mitigations are on.** For code you trust, `KernelArguments = ["mitigations=off"]` speeds up programs that
  make many system calls. It weakens the separation between programs inside the guest.

## Nested virtualization

`NestedVirtualization = true` gives the guest a working `/dev/kvm`, so it can run its own VMs with QEMU or Firecracker.
It needs an x64 host whose hypervisor allows it; `LinuxVm.GetCapabilities().NestedVirtualization` tells you. The inner
VMs' memory comes out of `MemoryMb`. It has been tested on AMD processors only.

## Metrics

MicroVM.NET records metrics with .NET's built-in `System.Diagnostics.Metrics`, named after OpenTelemetry's conventions.
Nothing is sent anywhere until your app listens to the `MicroVM` meter. With the OpenTelemetry packages:

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics
    .AddMeter("MicroVM")
    .AddMeter("System.Net.Http") // registry requests: timing and status codes
    .AddOtlpExporter());
```

To look at a running app without changing it: `dotnet-counters monitor -n <app> --counters MicroVM`.

| Metric | What it tells you |
|---|---|
| `microvm.vm.start.duration` | How long starts take, and how many fail (`error.type`). `microvm.image.converted` separates first starts of an image from cached ones |
| `microvm.vm.start.phase.duration` | Which part is slow, in `microvm.vm.start.phase`: `image`, `create`, `boot` or `main_process` |
| `microvm.vm.active` | VMs running now |
| `microvm.vm.memory.limit` | Memory given to those VMs. A guest doesn't return memory until it stops, so plan for this figure |
| `microvm.vm.stops` | VMs that ended. A `microvm.vm.stop.reason` of `unexpected` is a crash, or a guest that powered itself off |
| `microvm.exec.duration` | How long commands ran, with `process.exit.code`, or `error.type` when there is none (`killed`: cancelled or disposed) |
| `microvm.exec.active` | Commands running now |
| `microvm.image.download.size` | Bytes of images downloaded, by registry |

The exec metrics leave out the image's main process. Starts carry the image's name without its tag
(`container.image.name`); commands, paths and environment variables are never recorded.

## Test your code without a VM

`LinuxVm` implements `ILinuxVm`. Code that takes the interface can be given a fake in unit tests, written by hand or by a
mocking library:

```csharp
public sealed class Linter(ILinuxVm vm)
{
    public async Task<bool> IsCleanAsync(string path) => (await vm.ExecAsync(["lint", path])).ExitCode == 0;
}
```

- `IVmProcess` and `IHostCommandCall` are interfaces too. `ExecResult` and `VmConnection` have public constructors: a
  connection can wrap any stream, such as a `MemoryStream`.
- With a mocking library, set up the methods with three parameters: `(command, options, cancellationToken)`. The form with
  a token but no options is an extension method that calls them with `null` options.
- Only `LinuxVm.StartAsync` starts a VM. It is static, so call it where your app is put together and pass the VM on.
- Later versions may add members to these interfaces. A fake written by hand then needs them too.

## Differences from Docker

Most images run unchanged. These things differ:

- **Files an image has in `/tmp` are hidden,** because `/tmp` is a file system of its own.
- **User namespaces can't be created,** so rootless containers and sandboxes built on them, such as Chromium's, don't
  work.
- **Control groups aren't mounted.** Root can mount them: `mount -t cgroup2 none /sys/fs/cgroup`.
- **The kernel has no modules.** What isn't built in isn't available. `iptables` with DNAT rules, for example, fails.
  nftables and NAT are built into the x64 kernel only, for [nested VMs](#nested-virtualization).
- **Processes aren't restricted.** Root in the guest has every capability; the VM is the boundary.
- **The image's process isn't PID 1.** MicroVM.NET's agent is, and it cleans up orphaned processes.
- **The main process's input stays open,** as with `docker run -i`. See [The main process](#the-main-process).
- Health checks, restart policies and volumes declared in an image are ignored. `HOSTNAME` isn't set.

## Errors and troubleshooting

| Exception | Meaning |
|---|---|
| `ArgumentException` | An option is wrong. Most are checked before anything is downloaded |
| `InvalidOperationException` | A call on a VM that was stopped or disposed, or on a process that has exited |
| `HostNotSupportedException` | This machine can't run the VM. The message says how to fix it |
| `ImageException` | The image wasn't found, couldn't be downloaded, or is malformed |
| `ProcessStartException` | A command, or the image's main process, can't be started. The message says why |
| `FileNotFoundException`, `UnauthorizedAccessException` | From `ReadFileAsync` and `WriteFileAsync`, about a file in the guest |
| `SocketException` | `ConnectAsync` could not connect |
| `VmFailedException` | The VM didn't start in time or went down. `CleanConsoleTail` has its last console output |
| `LinuxVmException` | Anything else, such as a host port already in use or a full disk. It is also the base class of the four VM exceptions above, so catching it covers them |

To check a machine without starting a VM, call `LinuxVm.GetCapabilities()`. If `CanRun` is false, `Reason` says why and
how to fix it.

- **"Windows Hypervisor Platform is not enabled":** run the command in the message in an elevated PowerShell, then
  restart Windows.
- **"can't open /dev/kvm":** add your user to the `kvm` group and log in again. In WSL2, run
  `wsl --terminate <distro>` from Windows instead.
- **KVM isn't available in a cloud VM or WSL2:** the outer machine must allow nested virtualization.
- **"This app runs as x64 under Rosetta"** (macOS): run your app with an arm64 .NET, the default on Apple silicon.
- **"Hypervisor.framework is not available"** (macOS): the Mac is itself a VM without nested virtualization, or
  `sysctl kern.hv_support` is 0.
- **openvmm fails at once on macOS with a hypervisor error:** its code signature lost the
  `com.apple.security.hypervisor` entitlement, for example because it was re-signed. Restore it from the runtime
  package.
- **Can't connect to a forwarded port:** the program may still be starting, or may listen only on `127.0.0.1` in the
  guest.
- **The VM doesn't start:** set `KernelArguments = ["loglevel=7"]` and print `CleanConsoleTail` to see the kernel's
  messages.
- **Printing guest output:** it can contain terminal escape sequences. Pass it through `GuestText.Clean` before writing
  it to a log.
