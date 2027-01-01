# How it works

What happens between `LinuxVm.StartAsync` and a running program, for readers who want to know what is underneath or
who are about to change it. To use the library, start with the [Guide](guide.md). The design decisions and their
reasons are in [SPEC.md](SPEC.md) and [decisions.md](decisions.md).

- [The big picture](#the-big-picture)
- [Starting a VM, step by step](#starting-a-vm-step-by-step)
- [From image to disk](#from-image-to-disk)
- [The virtual machine](#the-virtual-machine)
- [Inside the guest](#inside-the-guest)
- [Running commands](#running-commands)
- [Host commands](#host-commands)
- [Networking](#networking)
- [Shared folders](#shared-folders)
- [Stopping, and what happens when things die](#stopping-and-what-happens-when-things-die)
- [Files on the host](#files-on-the-host)
- [Where the code is](#where-the-code-is)

## The big picture

A Docker image is a file system plus a note saying which program to run. It has no kernel. MicroVM.NET turns the file
system into a disk, boots a Linux kernel of its own with that disk, and starts the program.

```
 your .NET app
 ┌───────────────────────┐
 │ MicroVM.NET           │──── HTTPS ────► registry
 └───┬───────────────┬───┘
     │ gRPC          │ agent protocol
     │ (Unix socket) │ (Unix socket ► vsock)
 ┌───▼───────────────┼─────────────────────────┐
 │ openvmm process   │                         │
 │ (one per VM)      │   network, shares, disk │
 │  ┌────────────────▼──────────────────────┐  │
 │  │ VM: Linux kernel                      │  │
 │  │     /init, the agent (PID 1)          │  │
 │  │     your image's processes            │  │
 │  └───────────────────────────────────────┘  │
 └─────────────────────────────────────────────┘
   Windows Hypervisor Platform, KVM or Hypervisor.framework
```

Three files make this work, and the runtime packages ship them for each host:

| File | What it is |
|---|---|
| `openvmm` | [OpenVMM](https://github.com/microsoft/openvmm), the virtual machine monitor: it asks the hypervisor for a VM and emulates its devices. A pinned commit with our patches, most of them small |
| `vmlinux` (`Image` on arm64) | The guest's Linux kernel, unmodified source with a trimmed configuration |
| `init` | The guest agent: a static C# program built with Native AOT. It is the first process in the VM and carries out the host's requests |

There is no background service. Each VM is one `openvmm` process, a child of your app.

## Starting a VM, step by step

1. **Check the options,** then the host (is the hypervisor there and usable?), and find the runtime files.
2. **Prepare the image:** resolve its name and, if it isn't cached, download the layers and convert them to a disk
   image.
3. **Start `openvmm`** in a new private folder and wait for its management socket: `openvmm` closes its standard output
   once the socket is open. This happens during step 2, because `openvmm` needs the image only in step 4.
4. **Create the VM,** paused. Forwarded ports are opened here. If a port the library picked was taken in the meantime,
   it picks another, up to three attempts; if you chose the port, the start fails and names it.
5. **Connect the serial console,** so no boot message is lost. The last 64 KiB are kept for error messages.
6. **Resume.** The kernel boots, the agent mounts the disk and listens. `StartTimeout` covers boot until the main
   process has started.
7. **Configure.** The agent connects to the host once it is ready, and the host answers with the time, host name,
   network settings, shares and the names of the host commands. Both sides check that they speak the same protocol
   version.
8. **Start the main process** and return.

If any step fails or is cancelled, everything started so far is torn down before the exception reaches you.

The last step waits until the process runs, so a command that doesn't exist fails the start. It doesn't wait until a
server is ready to answer.

## From image to disk

### Download

The name is parsed as Docker does it, and the registry is asked for the image's manifest. A tag that was pulled before
isn't looked up again, unless `Pull` is `PullPolicy.Always`. For an image with several platforms, the one matching the
host's CPU is chosen.

If the registry refuses a request, it says what it wants. Most want a token from a token server, which gives one
anonymously for public images and in return for `RegistryCredentials` for private ones. Some want the user name and
password with every request. What worked is remembered until your app ends, for starts with the same login.

Up to four layers are downloaded at a time, fewer on machines with fewer CPUs. A download that drops or stalls is
retried from the start, up to three attempts. Each blob's size and SHA-256 are checked before it enters the cache, and
the uncompressed layer is checked against the image's config. Layers may be gzip, zstd or uncompressed.

### Flatten

An image is a stack of tar archives, where a later layer can replace or delete files from earlier ones. The flattener
merges them without unpacking anything to the host's disk, where Windows couldn't store Linux names, owners and modes:

1. It reads the tar headers of every layer, in order, and builds the final tree in memory. Marker files say what a
   layer deletes: `.wh.name` removes one entry, `.wh..wh..opq` hides everything earlier layers put in a folder.
2. It reads the layers again and copies the content of only the files that survived.

Owners, modes, times, symlinks, hard links, device nodes and extended attributes are kept. Paths that would leave the
root, corrupt archives and unknown entry types are refused.

### Write

The result is one [EROFS](https://docs.kernel.org/filesystems/erofs.html) file: a read-only Linux file system, here
uncompressed with 4 KiB blocks, written directly by C# code. The same image always gives the same bytes. It is cached
under the image's digest, so later starts skip all of the above, and VMs running the same image share one file.

## The virtual machine

The VM has no BIOS and no boot loader: OpenVMM loads the kernel into memory and jumps to it. Along with the kernel
comes a tiny initial file system that holds little more than the agent.

The devices are virtio devices on a PCI Express bus:

| Device | Used for |
|---|---|
| Block | The image disk, read-only |
| Block | The temporary disk, if `TempDisk` is set |
| Socket (vsock) | The connection between host and agent |
| Network | Present unless `Network` is `null` |
| File system (virtio-fs) | One for each shared folder |
| Random numbers | Entropy for the guest |

A serial port carries the kernel's console.

The kernel is a 6.18 long-term release with everything built in and no loadable modules. Drivers for hardware a VM
never has (graphics, sound, USB, Wi-Fi) are left out to save memory. So are kernel tracing (`/sys/kernel/tracing`)
and IPv6 IPsec, to start faster. On x64 it includes KVM, for nested virtualization, and reads the time from a page
OpenVMM provides, without leaving the VM. The exact configuration ships in each runtime package as
`licenses/kernel-config`.

## Inside the guest

The agent runs as PID 1 and builds the image's view of the world:

1. It mounts `/proc`, `/sys` and `/dev`.
2. It finds the image disk by its serial number and mounts it read-only.
3. It puts a writable layer over it with overlayfs, in memory (tmpfs) or on the temporary disk (ext4). Reads come from
   the image and writes go to that layer, so the image never changes.
4. It mounts fresh `/proc`, `/sys`, `/dev`, `/dev/pts`, `/dev/shm` and `/tmp` in the image's root, and adds the links
   `/dev/stdin`, `/dev/stdout`, `/dev/stderr` and `/dev/fd`, which many images log through.
   With a temporary disk, `/tmp` is a folder on it, so its files are still there when another VM uses that disk.
5. It listens for the host.

The `Configure` request then sets the clock, the host name, `/etc/hosts`, the network with `/etc/resolv.conf`, and
mounts the shares. If there are host commands, it adds those too.

## Running commands

### The protocol

The agent listens on vsock port 1024 and accepts connections only from the host. On the host, OpenVMM offers this as a
Unix socket in the VM's private folder.

A request has a connection to itself while it runs: `Configure`, `Exec`, `Connect`, `ReadFile`, `WriteFile` or
`Shutdown`, and `HostCommand`, which the guest starts (see [Host commands](#host-commands)). The host opens it, except
for `Configure`, which uses the connection the agent makes when it is ready. When a request has ended normally, the
host keeps its connection for a later one, because opening one takes about as long as the rest of a short request.
Messages are small binary frames, each a 4-byte length, a 1-byte type and the content, at most 1 MiB. An `Exec`
connection carries input and signals one way, and output and finally the exit code the other. The full layout is in
[SPEC.md, section 8](SPEC.md#agent-protocol).

### Launching a process

A .NET program can't safely `fork`, so the agent starts itself again as a small launcher. The launcher starts a new
session, changes its root to the image, looks up and switches to the user, changes to the working directory, and
replaces itself with your command.

Starting that copy takes longer than most of what it then does, so two of them always wait for work (`/init --helper` in
`ps`). A command takes one, and the agent replaces it a moment later.

Commands and environments reach the launcher through its standard input, not on a command line, because every user in
the guest can read command lines.

Reading and writing a guest file works the same way, but the copy of the agent stays itself: it copies between the
file and its standard input or output, which the agent passes on, and then waits for the next file. So a slow file never
holds up the agent, and a small one takes a fraction of a millisecond.

### Buffers

If you don't read a process's output, it must not fill your app's memory. Each output stream holds up to 1 MiB on the
host. After that the host stops reading the connection, the agent stops reading the process, and the process waits when
it next writes. Input works the same way in the other direction, with at most 16 unacknowledged pieces of up to 60 KiB.

The main process is the exception. Many apps never read its output, and it mustn't hang because of that, so what
doesn't fit is dropped.

### Cancelling

Cancelling an `ExecAsync` or disposing a process closes its connection. The agent then kills the process group. A child
that moved to its own session survives until the VM stops.

## Host commands

A host command is a function of your app that a program in the guest runs. The guest can't connect to your app, so your
app does the connecting beforehand:

1. After `Configure`, the host opens four connections to the agent's vsock port 1026 and leaves them idle.
2. For each command name the agent adds a program to `/run/host/bin` in the image. The mount is read-only, though root in
   the guest can make it writable again, and then break host commands for that VM. The programs are all hard links to the
   agent's own binary, which works in any image because it needs no libraries. It finds out from its file name what it is.
3. When somebody runs one, it asks the agent for a connection, over a Unix socket in `/run/host`. The agent passes it one
   of the idle ones, as an open file. From then on the program talks to the host directly, and the agent has no part in
   the call.
4. The program sends its name, arguments and working directory. The host opens a new idle connection for the next one and
   calls your function.
5. Output goes to the program as it is written, and finally the exit code. The program reads its own standard input only
   once your function does.

Killing the program closes its connection, which is how the host knows to cancel your function. When 64 calls are running,
the host opens no more idle connections, so further programs wait in the agent's queue.

## Networking

OpenVMM contains a user-mode network stack, called consomme. It reads the guest's packets, opens ordinary sockets on
the host for them, and passes the data on. To your network, the guest's traffic looks like traffic from `openvmm`. This
needs no virtual network adapter, no driver and no admin rights.

By default the guest is `192.168.127.2` and the gateway, which also answers DNS (except with `NetworkAccess.None`), is
`192.168.127.1`. The agent sets these directly; there is no DHCP. Each VM has a network of its own, so they can all use
the same addresses.

- **Forwarded ports** are sockets that `openvmm` opens on the host and connects to the guest.
- **`ConnectAsync`** doesn't use this network. The agent connects to the server inside the guest and passes the bytes on
  over vsock.
- **`NetworkAccess` and network rules** are checked when the guest starts something: a new TCP connection, a UDP packet or
  a ping. A refused TCP connection fails at once; the others are dropped. The check runs in `openvmm` (one of our
  patches), so root in the guest can't change it.
- **`host.vm.internal`** is an extra address in the guest's network that leads to the host's `127.0.0.1`. The agent
  writes it to `/etc/hosts`. It exists only with `Local` and `Full`.
- **IPv6** is available only with `Full`. Devices on a LAN often have public IPv6 addresses, so the other values
  couldn't tell them from the internet.

## Shared folders

Each share is a virtio-fs device. The guest's file operations become requests that `openvmm` carries out on the host
folder with your account's rights. Nothing is cached for long, so changes show at once on both sides, and every file
opened costs a round trip to the host.

A read-only share is enforced twice: the guest mounts it read-only, and the host refuses writes anyway.

On NTFS, Linux owners and modes are kept as extended attributes on the files. On a Linux or macOS host, the files' own
are used. OpenVMM's virtio-fs works on Windows and Linux; one of our patches ports it to macOS, so every host shares
folders the same way.

## Stopping, and what happens when things die

`StopAsync` asks the agent to shut down. The agent sends SIGTERM to every process, waits until they have ended or the
grace period is over, sends SIGKILL to the rest, unmounts the shares and the temporary disk, flushes disks and powers
off. The host then ends `openvmm` and deletes the VM's private folder. If the guest doesn't answer, the host ends the VM anyway.

| What happens | Result |
|---|---|
| The main process exits | The VM keeps running until you stop it |
| The agent or the guest kernel crashes | The VM halts, `State` becomes `Crashed`, and pending calls fail with `VmFailedException` |
| The guest powers itself off | Also `Crashed`: you didn't ask for it |
| `openvmm` dies | The same |
| Your app dies, even when killed | `openvmm` notices that its standard input has closed and exits, which ends the VM |

The last row relies on another of our patches and works the same on every host. The dead app can't delete the
VM's private folder, and nothing removes it later. It holds only sockets.

A temporary disk is different, because it can be large. On Windows your app opens the file as delete-on-close, so Windows
deletes it once the app and `openvmm` are gone, though not after a power cut. On Linux and macOS the file is unlinked as soon as it is created. On
Linux `openvmm` opens it through `/proc/<pid>/fd/<n>`; macOS has no such path, so `openvmm` inherits that one file
descriptor when it starts and opens it as `/dev/fd/<n>`.

## Files on the host

By default, everything is under `%LOCALAPPDATA%\microvm` on Windows, `$XDG_DATA_HOME/microvm` or
`~/.local/share/microvm` on Linux, and `~/Library/Application Support/microvm` on macOS:

```
blobs/sha256/<digest>      manifests, configs and layers, as downloaded
refs/<hash>                which digest an image name pointed to when last looked up
rootfs/<id>-erofs3.img     converted images
rootfs/agent*.cpio         the initial file system that holds the agent
tmp/                       unfinished downloads and conversions
disks/                     temporary disks, unless you choose another folder (on Linux and macOS they have no visible name)
r/<id>/                    one private folder per running VM, with its sockets
```

With `ImageCacheDirectory`, `blobs/`, `refs/`, `rootfs/` and `tmp/` are in the folder you chose instead.

Files are written under a temporary name and then renamed, so a crash can't leave half an image, and several apps can
share the cache. If two of them convert the same new image at once, both do the work and one result is kept.

When `RuntimeDirectory` is set, the runtime files are looked for only there. Otherwise they are looked for next to
your app: in `runtimes/<rid>/native`, then the app folder, then `microvm-runtime`. All three files must be in the
same place.

## Where the code is

| Folder | Contents |
|---|---|
| [`src/MicroVM`](../src/MicroVM) | The public API and the start, exec and stop logic |
| [`src/MicroVM.Images`](../src/MicroVM.Images) | Registry client, archives, flattener, EROFS writer, cache |
| [`src/MicroVM.OpenVmm`](../src/MicroVM.OpenVmm) | Starting and controlling `openvmm` |
| [`src/MicroVM.Hosting`](../src/MicroVM.Hosting) | Everything specific to Windows, Linux or macOS hosts |
| [`src/MicroVM.Protocol`](../src/MicroVM.Protocol) | The agent protocol, used by both sides |
| [`src/MicroVM.Agent`](../src/MicroVM.Agent) | The guest agent |
| [`src/MicroVM.Debug`](../src/MicroVM.Debug) | Other ways to boot, for debugging the library and its tests. Not in the packages |
| [`kernel`](../kernel) | The guest kernel's configuration and build script, and the hashes of the built kernels |
| [`third_party/openvmm`](../third_party/openvmm) | The pinned OpenVMM version, our patches, and the hashes of the built `openvmm` files |

[Building from source](building.md) explains how they fit together in a build.
