# MicroVM.NET

Run Docker images from C#, each in its own small Linux VM. No Docker, no daemon, and no admin rights once the
hypervisor is on.

You name an image, and MicroVM.NET downloads it, boots it with its own Linux kernel, and gives you an object to run
commands, reach ports and share folders. Dispose the object and the VM is gone. It suits throwaway databases in
tests, Linux tools called from a .NET app, scripts that call back into your app, and builds that need a clean Linux.

> **Security:** each image runs in a VM of its own, with its own kernel. The VMM outside it runs with your app's rights,
> and there has been no outside security review. [Security](docs/security.md) says what is protected and what isn't.

## Quick start

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and a [supported host](#requirements). Save this as
`hello.cs`:

```csharp
#:package MicroVM.NET@1.*
using MicroVM;

// Boot nginx in a VM. The first run downloads the image; later runs use the cached copy.
await using LinuxVm vm = await LinuxVm.StartAsync(new()
{
    Image = "nginx:alpine",
    Network = new() { Ports = { new(HostPort: 0, GuestPort: 80) } }, // 0 = any free port on 127.0.0.1
});

// Run a command in the VM.
ExecResult result = await vm.ExecAsync(["uname", "-a"]);
Console.WriteLine(result.StandardOutput);

Console.WriteLine($"nginx is at http://127.0.0.1:{vm.Ports[0].HostPort}/ - press Enter to stop the VM.");
Console.ReadLine();
```

Then run it:

```sh
dotnet run hello.cs
```

This VM can reach the internet. For one without a network, see [http-client.cs](samples/http-client.cs).

In a project, add the package and leave out the `#:package` line:

```sh
dotnet add package MicroVM.NET
```

The package brings everything it needs: the VMM ([OpenVMM](https://github.com/microsoft/openvmm)), a Linux kernel and
a small guest agent.

## Set up your coding agent

A [skill](skills/microvm-net/SKILL.md) teaches Claude Code and other coding agents to use the package correctly: which
options to choose, how to wait for a server, and the mistakes to avoid. It is one file. Run this in your project's
folder (in PowerShell, write `curl.exe` instead of `curl`):

```sh
curl --create-dirs -fsSLo .claude/skills/microvm-net/SKILL.md https://raw.githubusercontent.com/Vake93/MicroVM.NET/main/skills/microvm-net/SKILL.md
```

Then ask for what you need, such as "use MicroVM.NET to run our integration tests against PostgreSQL". Claude Code finds
the skill by itself; `/microvm-net` loads it by hand. To have it in all your projects, put it in `~/.claude/skills`
instead. For another agent, use the folder where it looks for skills, such as `.agents/skills`. Run the command again to
update it.

## Let scripts call your app

A script or an AI agent in the VM can run functions of your app as if they were commands. It needs no network for that,
so these functions can be all that it reaches:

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
        { "save-result", async (call, ct) => { await db.SaveAsync(await call.ReadInputAsync(ct), ct); } },
    },
});
await vm.ExecAsync(["sh", "-c", "analyse --price $(get-price bolts) | save-result"]);
```

The [guide](docs/guide.md#let-the-guest-call-your-app) has the details, and [host-commands.cs](samples/host-commands.cs)
a complete example.

## What it does

- **Images:** pulls public and [private](docs/guide.md#private-images) images from Docker Hub and other registries, or
  reads a `docker save` or OCI archive.
- **Commands:** runs the image's own process and any others you start, with separate stdout, stderr and exit codes.
  `RunInteractiveAsync(["sh"])` gives you a shell, like `docker exec -it`.
- **Host commands:** scripts and AI agents in the VM call functions of your app like ordinary commands, without a network.
  They reach only the functions you list. See [below](#let-scripts-call-your-app).
- **Network:** forwards TCP and UDP ports. By default the VM reaches the internet, but not your LAN or your machine;
  you can also choose none, local only, or everything.
- **Files:** shares host folders with the VM, read-write or read-only, and reads and writes single files in the guest.
- **Nested VMs:** can offer `/dev/kvm` inside the VM (x64 hosts).
- **Clean up:** the VM stops when you dispose it, and also if your app crashes.
- **Metrics:** start times, running VMs, crashes and more, ready for OpenTelemetry. See the
  [guide](docs/guide.md#metrics).
- **Progress:** follow a start from the download to the running VM, with percentages. See the
  [guide](docs/guide.md#follow-a-start).

## Requirements

.NET 10, virtualization turned on in the firmware (BIOS/UEFI), and one of:

- **Windows 11 x64**, any edition, with the Windows Hypervisor Platform. Turn it on once in an elevated PowerShell,
  then restart:

  ```powershell
  Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -All
  ```

- **Linux x64 or arm64** with KVM, glibc 2.34 or newer and OpenSSL 3 (`libssl.so.3`). Your user needs access to
  `/dev/kvm`; add yourself once, then log in again:

  ```sh
  sudo usermod -aG kvm $USER
  ```

- **macOS 13 or newer on Apple silicon.** Nothing to turn on: the package's `openvmm` is signed with the hypervisor
  entitlement. Intel Macs aren't supported.

`LinuxVm.GetCapabilities()` tells you whether this machine's hypervisor can run VMs and, if not, why.

## Limitations

**Security**

- **The VMM has no sandbox of its own.** It runs with your rights, so a guest that broke out of the VM would have them
  too. The image parser and the agent protocol haven't been fuzzed, and there has been no outside security review.
- **The guest can reach the internet** unless you set `Access` to `None` or `Local`, or `Network` to `null`.
- **Shared folders are accessed as you,** and are writable unless you set `ReadOnly`.
- **No limits** on CPU time, network or shared-folder disk use, beyond the CPU count, memory and disk size you set.

**Features**

- Logins saved by `docker login` aren't used: pass the credentials for a private image yourself.
- Images must match the host's CPU: `linux/amd64` on x64, `linux/arm64` on arm64.
- Changes inside the VM live in its memory and are lost when it stops, or on a
  [temporary disk](docs/guide.md#temporary-disks) that is deleted with your app. Use a shared folder to keep files.
- Shared folders are slow with many small files, and file watchers in the guest don't see changes made on the host.
- A VM keeps the memory it has used until it stops.
- Downloaded images are never deleted automatically. You can [choose their folder](docs/guide.md#images) and delete it
  yourself.

## Learn more

- [Guide](docs/guide.md): every option, with examples and troubleshooting
- [How it works](docs/how-it-works.md): from an image name to a running VM
- [Security](docs/security.md): what is protected and what isn't
- [Samples](samples): running an image like `docker run`, a shell, a static web server, `HttpClient` without a network,
  Redis for tests, a Python script runner, a script that calls your app, a document converter
- [Building from source](docs/building.md)

## Licence

MIT. The runtime packages it depends on also contain the Linux kernel (GPL-2.0), which runs inside the VM as a
separate program. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
