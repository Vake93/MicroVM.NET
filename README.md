# MicroVM.NET

Boot Docker/OCI images as Linux VMs from .NET. Each VM gets its own Linux kernel under the host's hypervisor (the
Windows Hypervisor Platform, or KVM on Linux), with the image as its user space. C# code runs commands in it, reaches
its ports and shares folders with it. No Docker, no daemon, and no admin rights once the hypervisor is on.
[OpenVMM](https://github.com/microsoft/openvmm) is the VMM.

> **Preview.** Windows 11 x64 and Linux (x64 and arm64) for now; macOS hosts are planned. The API may still
> change.
>
> **For trusted code only.** The VM keeps mistakes contained, but v1 is not a sandbox for untrusted code. See
> [What it does not protect against](#what-it-does-not-protect-against).

```csharp
using MicroVM;

await using LinuxVm vm = await LinuxVm.StartAsync(new()
{
    Image = "docker.io/library/nginx:alpine",
    Cpus = 2,
    MemoryMb = 1024,
    Network = new() { Ports = { new(Host: 8080, Guest: 80) } },
    Shares = { new("./site", "/usr/share/nginx/html") { ReadOnly = true } },
});

ExecResult result = await vm.ExecAsync(["nginx", "-v"]);
Console.WriteLine(result.StdErr);
```

## Requirements

.NET 10, on a CPU with virtualization enabled in the firmware, and one of these hosts.

**Windows 11 x64** (Home, Pro or Enterprise), with the Windows Hypervisor Platform. Turn it on once, from an elevated
PowerShell, then restart Windows:

```powershell
Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -All
```

**Linux x64 or arm64** with KVM and glibc 2.34 or newer (arm64 is tested on a Raspberry Pi 5). Images run for the
host's CPU: `linux/amd64` on x64, `linux/arm64` on arm64. Your user needs read and write access to `/dev/kvm`, which
usually means the `kvm` group. Add yourself once, then log in again (in WSL2: `wsl --terminate <distro>`):

```sh
sudo usermod -aG kvm $USER
```

In a VM (WSL2, a cloud VM) this needs nested virtualization. `LinuxVm.GetCapabilities()` says whether this machine
can run VMs and, if not, why.

## Install

```sh
dotnet add package MicroVM.NET --prerelease
```

That is all. `MicroVM.NET` depends on the runtime packages `MicroVM.NET.Runtime.win-x64`,
`MicroVM.NET.Runtime.linux-x64` and `MicroVM.NET.Runtime.linux-arm64`, which bring openvmm, the guest kernel and the guest agent for each host. They are
copied next to your app on build and publish; `dotnet publish -r <rid>` copies only that host's files.

## What it does

- Pulls public images from a registry (anonymous pulls only in v1) or reads a `docker save` / OCI archive
  (`ImageRef.FromArchive(path)`), and caches downloads and converted root file systems under
  `%LOCALAPPDATA%\microvm` (Windows) or `~/.local/share/microvm` (Linux). Nothing is evicted; delete the folder to
  free the space while no VM runs. Like `docker run`, a start uses the cached image even if its tag has moved since;
  set `Pull = PullPolicy.Always` to get updates.
- Boots the image read-only from an EROFS disk under a writable in-memory overlay. Changes are lost when the VM
  stops.
- Runs the image's entrypoint as the main process (`vm.MainProcess`), and runs more commands with separate
  stdout, stderr and exit codes (`ExecAsync`, `StartProcessAsync`).
- Interactive terminals, like `docker exec -it`: `RunInteractiveAsync(["sh"])` connects your console to a shell in
  the guest, with Ctrl+C, colours and resizing. `ExecOptions.Terminal` gives any process a terminal.
- NAT networking with TCP and UDP port forwarding, on `127.0.0.1` by default. `Network.Access` sets what the guest
  can reach, enforced on the host: `None`, `Local` (this machine and the LAN), `Public` (the internet only; the
  default) or `Full`. With `Local` or `Full`, `host.vm.internal` in the guest leads to this machine's `127.0.0.1`.
- Host folders shared read-write or read-only (virtio-fs).
- Nested virtualization on x64 hosts (`NestedVirtualization = true`): `/dev/kvm` in the guest, so it can run its own
  VMs. The inner VMs' memory comes out of `MemoryMb`, so raise it.
- `StopAsync` sends SIGTERM to the main process, waits for a grace period, then powers off. If your process dies,
  its VMs die with it.

## Samples

Single-file apps in `samples/`, run with `dotnet run samples/<name>.cs -- <args>` from a clone, or published as Native
AOT apps with `dotnet publish samples/<name>.cs`. On Windows the first build also builds the guest agent, which needs
Docker running on a fresh clone:

- `run.cs`: an image's main process and its output, like `docker run`.
- `shell.cs`: a shell in an image, like `docker run -it`.
- `serve.cs`: previews a static website, with nginx serving a folder from your machine through a read-only share.
- `redis.cs`: Redis as a throwaway dependency for a test, used with StackExchange.Redis, without Docker.
- `script.cs`: runs a Python script with no network, its folder read-only and a time limit.

## Performance notes

- **Shares are slow for many small files:** every open and stat goes to the host. Copy a source tree into the guest
  (`cp -r /src /work`), build there, and copy the results back.
- **A VM keeps the memory it has touched** until it stops, even after the guest frees it: OpenVMM can't take it back
  yet. Give a VM the `MemoryMb` it needs, and don't leave idle ones running.
- **CPU vulnerability mitigations are on in the guest.** For code you trust, `KernelArguments = ["mitigations=off"]`
  makes programs that do many system calls faster. It weakens the separation between programs inside the guest.

## What it does not protect against

v1 assumes **you trust the image and the code that runs in the guest**. The VM isolates mistakes, not attacks. Do
not use it to run untrusted code. In particular:

- **The guest can reach the internet.** By default (`Access = Public`) it can't reach your LAN, private addresses or
  this machine, and the host enforces that, but anything it sends to the internet goes out from your machine. With
  `Local` or `Full` it can reach your LAN and every service on this machine's loopback. "LAN" means private ranges
  and the subnets this machine is connected to: a network behind another router that uses public addresses counts as
  internet. Set `Access = None` to keep only forwarded ports (no DNS either), or `Network = null` for a VM without a
  network.
- **`ConsoleTail` and process output are the guest's own text.** They can hold terminal escape sequences and forged
  lines. Print `CleanConsoleTail` instead, and pass process output through `GuestText.Clean` before writing it to a
  terminal or a log.
- **Shared folders are accessed as you.** The guest reads and writes shares with your account's rights; Linux
  permissions in the guest are not enforced against the host. Share only what the guest may change, and use
  `ReadOnly` where you can (it is enforced on the host as well as in the guest). Escape tests through symlinks,
  junctions and `..` found nothing reachable outside a share, but those tests went through Linux's own client: a
  guest that sends its own requests to the share server (root can, by loading another kernel or driving the device
  directly) was not tested.
- **On a Linux host, programs follow symlinks the guest makes.** A guest can create a link in a share that points at
  any path on the host. Don't let host programs trust links in a folder the guest writes to, as with
  `docker run -v`.
- **openvmm runs with your rights**, not in a restricted process. A guest that broke out of the VM would run as you.
- **No resource limits** beyond the CPU count and memory size you set. A guest can keep all its CPUs busy, use as
  much network bandwidth as it can, and fill the disk under a read-write share. Files it writes outside shares stay
  in its memory (up to half of it), so they can't fill your disk.
- **The guest control channel is root.** Anyone who can open the VM's socket can run commands as root in the guest.
  The sockets live in a private per-user folder under the cache folder above (mode 0700 on Linux), so this means
  programs running as you.
- The layer parser and the agent protocol have not been fuzzed, and there has been no outside security review.

What v1 does do: image digests are checked before anything is parsed; manifest, config and total uncompressed
size are capped (20 GiB by default); malformed layers and agent messages fail with a clear error; guest-supplied
strings are never used as host paths; environment values are never logged.

### Shared folders: other things to know

- Windows: on NTFS, guest `chmod` and `chown` are stored as NTFS extended attributes on your files. On FAT32 and
  exFAT they are not kept.
- Linux: modes and owners are the host files' own, as with `docker run -v`. Files the guest creates belong to you,
  and a guest `chown` to another user fails unless your process may change owners (root or `CAP_CHOWN`).
- NTFS is case-insensitive by default, so two names that differ only in case are the same file. Linux file systems
  are case-sensitive.
- File-change notifications don't cross into the guest: file watchers in the guest need polling.

## Licences

The library is MIT licensed (`LICENSE`). The runtime packages are `MIT AND GPL-2.0-only`, because they contain the
Linux kernel, which runs inside the VM as a separate program. They carry the kernel's licence, its exact build
configuration and a written offer for its source; see `THIRD-PARTY-NOTICES.md`.

## Building from source

See `CLAUDE.md` for the commands and `docs/SPEC.md` for the design. `build\pack.ps1` builds the four packages into
`artifacts\packages`.
