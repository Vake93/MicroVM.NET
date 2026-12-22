# MicroVM.NET

Boot Docker/OCI images as Linux VMs from .NET. Each VM gets its own Linux kernel under the Windows hypervisor, with
the image as its user space. C# code runs commands in it, reaches its ports and shares folders with it. No Docker,
no daemon, and no admin rights once the hypervisor is on. [OpenVMM](https://github.com/microsoft/openvmm) is the
VMM.

> **Preview.** Windows 11 x64 only for now; Linux and macOS hosts are planned. The API may still change.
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

- Windows 11 x64 (Home, Pro or Enterprise), on a CPU with virtualization enabled in the firmware.
- The Windows Hypervisor Platform. Turn it on once, from an elevated PowerShell, then restart Windows:

  ```powershell
  Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -All
  ```

- .NET 10.

`LinuxVm.GetCapabilities()` says whether this machine can run VMs and, if not, why.

## Install

```powershell
dotnet add package MicroVM.NET --prerelease
```

That is all. `MicroVM.NET` depends on `MicroVM.NET.Runtime.win-x64`, which brings `openvmm.exe`, the guest kernel
and the guest agent; they are copied next to your app on build and publish.

## What it does

- Pulls public images from a registry (anonymous pulls only in v1) or reads a `docker save` / OCI archive
  (`ImageRef.FromArchive(path)`), and caches layers and converted root file systems under
  `%LOCALAPPDATA%\microvm`.
- Boots the image read-only from an EROFS disk under a writable in-memory overlay. Changes are lost when the VM
  stops.
- Runs the image's entrypoint as the main process (`vm.MainProcess`), and runs more commands with separate
  stdout, stderr and exit codes (`ExecAsync`, `StartProcessAsync`).
- NAT networking with TCP and UDP port forwarding, on `127.0.0.1` by default.
- Host folders shared read-write or read-only (virtio-fs).
- `StopAsync` sends SIGTERM to the main process, waits for a grace period, then powers off. If your process dies,
  its VMs die with it.

## What it does not protect against

v1 assumes **you trust the image and the code that runs in the guest**. The VM isolates mistakes, not attacks. Do
not use it to run untrusted code. In particular:

- **The guest can reach your network.** With networking on (the default), the guest can connect to anything on your
  LAN and the internet, including services on this machine that listen on a LAN address. `AllowHostAccess = false`
  (the default) does not block the LAN. It also does not fully block the host's loopback: once a program on the
  host has connected to a forwarded port from `127.0.0.1`, the guest can reach the host's loopback through the
  address used for the replies. Set `Network = null` for a VM without a network.
- **Shared folders are accessed as you.** The guest reads and writes shares with your Windows account's rights;
  Linux permissions in the guest are not enforced against the host. Share only what the guest may change, and use
  `ReadOnly` where you can (it is enforced on the host as well as in the guest). Escape tests through symlinks,
  junctions and `..` found nothing reachable outside a share, but a hostile guest kernel was not tested.
- **`openvmm.exe` runs with your rights**, not in a restricted process. A guest that broke out of the VM would run
  as you.
- **No resource limits** beyond the CPU count and memory size you set: a guest can fill its overlay (in memory),
  use its CPUs fully, and use as much network as it can.
- **The guest control channel is root.** Anyone who can open the VM's socket can run commands as root in the guest.
  The sockets live in a private per-user folder under `%LOCALAPPDATA%\microvm`, so this means programs running as
  you.
- The layer parser and the agent protocol have not been fuzzed, and there has been no outside security review.

What v1 does do: image digests are checked before anything is parsed; manifest, config and total uncompressed
size are capped (20 GiB by default); malformed layers and agent messages fail with a clear error; guest-supplied
strings are never used as host paths; environment values are never logged.

### Shared folders: other things to know

- On NTFS, guest `chmod` and `chown` are stored as NTFS extended attributes on your files. On FAT32 and exFAT they
  are not kept.
- NTFS is case-insensitive by default, so two names that differ only in case are the same file.
- File-change notifications don't cross into the guest: file watchers in the guest need polling.

## Licences

The library is MIT licensed (`LICENSE`). The runtime package is `MIT AND GPL-2.0-only`, because it contains the
Linux kernel, which runs inside the VM as a separate program. It carries the kernel's licence, its exact build
configuration and a written offer for its source; see `THIRD-PARTY-NOTICES.md`.

## Building from source

See `CLAUDE.md` for the commands and `SPEC.md` for the design. `build\pack.ps1` builds both packages into
`artifacts\packages`.
