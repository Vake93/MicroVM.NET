# MicroVM.NET: run Docker images in Linux VMs from C#

Status: phases 1 (Windows), 2 (Linux) and 3 (macOS) are done. Updated 2027-01-01. Licence: MIT.

## 1. Goal

A .NET library that boots a Linux kernel in a hardware-isolated VM, with a Docker/OCI image as its user space, and lets C# code run commands in it, reach its ports and share folders with it. No Docker, no daemon, no admin setup beyond enabling the OS hypervisor.

```csharp
await using LinuxVm vm = await LinuxVm.StartAsync(new()
{
    Image = "docker.io/library/nginx:alpine",
    Cpus = 2,
    MemoryMb = 1024,
    Network = new() { Ports = { new(HostPort: 8080, GuestPort: 80) } },
    Shares = { new("./site", "/usr/share/nginx/html") { ReadOnly = true } }
});

ExecResult result = await vm.ExecAsync(["nginx", "-v"]);
```

### In scope for v1

- Pull an image from a registry, or read a `docker save` / OCI archive
- Boot it with a kernel supplied by the library
- Run the image's entrypoint, and run extra commands with separate stdout, stderr and exit codes
- NAT networking with TCP and UDP port forwarding
- Shared host folders, read-write or read-only
- Hosts: Windows 11 x64, then Linux x64 and arm64, then macOS arm64

### Host order

| Phase | Hosts | Result | Status |
|---|---|---|---|
| 1 | **Windows 11 x64** | v1, all features above | Done |
| 2 | Linux x64, then arm64 | Same features, KVM | Done |
| 3 | macOS arm64 | Same features, HVF; virtio-fs through our OpenVMM patch | Done |

### Out of scope for v1

Device passthrough (section 12), Windows guests, UEFI, displays, snapshots, VM-to-VM networks, IPv6 in the guest except with `NetworkAccess.Full`, forwarding ports of IPv6 host addresses, building images, running an image for a different CPU architecture, Windows 10, Windows arm64, Intel Macs.

## 2. Decisions

Change one only by adding a dated entry in `docs/decisions.md`.

| # | Decision | Why |
|---|---|---|
| D1 | **OpenVMM is the only VMM**, run as a child process and driven over gRPC | Direct Linux boot on all three OSes; no C API exists to P/Invoke; a VMM crash can't take down the caller |
| D2 | Pin one OpenVMM version and vendor its `vmservice.proto` | Upstream does not guarantee API compatibility between releases |
| D3 | OpenVMM types never appear in the public API. All use sits behind the internal `IVmBackend` | Upstream API changes stay in one project, and tests can use a fake backend |
| D4 | **Windows is built first**, and is finished before other hosts start | Upstream runs its VM tests there, publishes a prebuilt x64 binary, and supports virtio-fs, so it carries the least risk |
| D5 | Shares use **virtio-fs** on every host (changed 2026-12-26). On macOS through our OpenVMM patch 0011, which ports it | One share path behaves the same everywhere, and it was 2–15× faster than a 9P server of our own over vsock |
| D6 | The guest agent is **C# with Native AOT**: one static `linux-musl` binary | One language, and the protocol code is shared with the host. `Process` can't set a numeric uid/gid or chroot, so the agent re-runs itself as a small launcher that does (section 8) |
| D7 | The host dials the guest, with one exception: at boot the agent connects to the host once, to say it is ready (changed 2026-12-24) | One direction to secure and reason about. The exception replaces polling, which slowed the start. Host commands keep to this: the guest starts them, but over connections that the host opened beforehand |
| D8 | Rootfs is an **initramfs** first (M1), then **EROFS + tmpfs overlay** (M5). With a `TempDisk`, the overlay's writable layer is on that disk instead of a tmpfs | initramfs is simple and pure C#, but holds the whole image in RAM. A temporary disk lets a guest write more than fits in its memory |
| D9 | Never unpack image layers onto the host file system | Windows and macOS lose ownership, modes, symlinks and case-sensitive names |
| D10 | Target `net10.0` | LTS. `ZstandardStream` needs .NET 11, so use a managed zstd package for zstd layers |
| D11 | Forwarded ports bind to `127.0.0.1` unless the caller says otherwise. Always send `host_address` explicitly | OpenVMM's documented CLI default is all interfaces |
| D12 | Host differences live behind one internal interface, `IHostPlatform` (section 6). Everything else must compile and pass unit tests on any OS | Adding Linux and macOS later shouldn't touch shared code |
| D13 | The product is **MicroVM.NET**, and may be renamed. Only the repository and package IDs carry that name. Projects and namespaces use `MicroVM`, and no public type name contains it | Keeps a later rename cheap |
| D14 | The code is **MIT** licensed. The Linux kernel stays GPLv2 and ships in the separate runtime package | Keeps the two licences apart |
| D15 | v1 pulls from registries anonymously, or with **credentials the caller passes** (changed 2026-12-25). It doesn't read Docker's stored logins | Private images need a login. Docker's are often behind credential helpers, which are other programs to run |
| D16 | v1 runs **code the caller trusts**. It is not a sandbox for hostile code | Avoids extra hardening now. Section 11 lists what must change first |

## 3. Verified facts and open assumptions

### Verified by reading source or docs on 2026-12-21

OpenVMM facts were first read at tag `openvmm-v0.6.0`, then re-read at commit `ea38b801` (0.7.0); details in `docs/decisions.md`, 2026-12-21. The pin has moved since (`third_party/openvmm/VERSION`): each move reviews what changed upstream and corrects this section. Where they differ, the pinned commit wins.

- `openvmm --rpc path=<socket>,transport=grpc` serves gRPC on a Unix socket. Service: `vmservice.VM`.
- One VM per OpenVMM process. `CreateVM` leaves the VM paused; `ResumeVM` starts it; `WaitVM` returns on halt, with no reason or exit code. At 0.7.0, `PropertiesVM` reports `halt_reason` (e.g. `PowerOff`).
- Direct boot on x64 takes an **uncompressed ELF `vmlinux`**. At 0.7.0 the guide says `bzImage` works too; untested, and we keep `vmlinux`. On arm64 use the uncompressed `Image` (4K pages).
- **Direct boot has no PCI bus by default.** Virtio devices are invisible unless the config declares a PCIe root complex with one root port per device.
- Serial port index `0` is COM1. The backend is a Unix socket path. Guest console: `ttyS0` on x64, `ttyAMA0` on arm64.
- `VirtioVsock.socket_path` is a Unix socket on the host. To reach guest port N: connect, send `CONNECT N\n`, read one `OK <port>\n` line, then the stream is raw.
- `consomme` is a user-mode NAT with DHCP and DNS. Guest IP, gateway and subnet can be set explicitly. No multicast.
- `allow_host_local_access = false` covers loopback, unspecified and link-local addresses only.
- virtio-fs `mount_options` are separated by `;`, and `ro` makes the share read-only on the host side.
- gRPC rejects Windows device assignment. VFIO is Linux-only and experimental.
- Tagged releases are source-only. OpenVMM's CI publishes an `x64-windows-openvmm` artifact on each successful run, which needs a GitHub login to download. Building needs Rust 1.97 or newer. Since M3 we build `openvmm.exe` ourselves from the pinned commit plus the patches in `third_party/openvmm/patches`, so the CI artifact is no longer used. The builds for all four hosts are assets of the GitHub release `openvmm-<commit>-<patch set>`, as the kernels are of `kernel-<version>-<build>`. git has their hashes, under `third_party/openvmm/prebuilt/<commit>-<patch set>/<rid>/`, and `build/build.cs` (target `Stage`) downloads the files there.
- `cargo xflowey restore-packages` in the OpenVMM repo downloads a prebuilt test kernel and initrd, good enough for M0. They come from the `microsoft/openvmm-deps` GitHub release pinned in `flowey/flowey_lib_hvlite/src/_jobs/cfg_versions.rs`, and can be downloaded from there directly.
- Guest power action defaults at 0.7.0: reset and watchdog **restart**, shutdown and crash halt.

Windows:

- Windows 11 is required, because of the hypervisor APIs OpenVMM uses. Windows 10 is not supported.
- The backend is Windows Hypervisor Platform (WHP), an optional Windows feature named `HypervisorPlatform`. It is separate from the full Hyper-V role. Enabling it needs admin rights and a restart, once.
- The management, vsock and serial endpoints all work as Unix sockets on Windows. Serial also accepts named pipes; we use sockets everywhere.
- virtio-fs can store Linux modes, owners and special files with the `metadata` option, where the file system supports it (NTFS). Without it, `chmod` is limited. **Linux permissions are not enforced** by the share either way.
- The virtio-fs `sandbox` option hides files marked hidden and cloud placeholders such as OneDrive files. Despite the name, it is not an escape protection.
- A kernel with both Hyper-V and virtio vsock drivers needs one of them disabled at boot. Our kernel includes only the virtio one. With the prebuilt test kernel, add `initcall_blacklist=hv_sock_init`, as OpenVMM's own tests do.

Later hosts:

- virtio-fs and virtio-9p are compiled only for Windows and Linux upstream. Our patch 0011 builds virtio-fs on macOS too.
- On macOS the binary must be signed with the hypervisor entitlement: `build_support/macos/entitlements.xml` in the OpenVMM repo. Minimum macOS 13.
- OpenVMM's CI only runs clippy for macOS. Treat macOS as the least-tested host.

OpenVMM is MIT licensed.

### Verified by running it on 2026-12-21

Tested with .NET 8 (JIT) as PID 1 in a Linux PID namespace, not with Native AOT and not in a VM. .NET 10's `pal_signal.c` has the same PID 1 rule.

- `Process` works from PID 1. 100 concurrent children, each leaving an orphan, all returned the right exit code and left no zombies.
- The launcher approach in section 8 sets uid, gid, supplementary groups, chroot and working directory correctly. Exit codes 127, 126 and 128 + signal come out right.
- `PosixSignalRegistration` handles SIGTERM in PID 1.
- **As PID 1, the runtime reaps every child itself when it handles SIGCHLD.** A custom `waitpid` in a SIGCHLD handler got nothing: 0 of 5 children.
- .NET ignores SIGPIPE, and that setting is inherited through `execve` unless reset.
- Without `InvariantGlobalization`, the agent crashes at startup when ICU is missing.

### Verified by running it in M0 on 2026-12-21

Windows 11 build 26300 x64, OpenVMM `ea38b801`, OpenVMM's 6.18 test kernel. Full results in `docs/decisions.md`.

- A1: OpenVMM direct-boots Linux on WHP with PCIe virtio devices working, configured only through gRPC.
- A2: `Grpc.Net.Client` works with OpenVMM's gRPC server over a Unix socket on Windows.
- A3: virtio-vsock and consomme port forwarding work on Windows.
- A4: A virtio-fs share of an NTFS folder works, including symlinks and `metadata`.
- A5: Kestrel serves gRPC over vsock from a static Native AOT binary. **`Accept` on a `Socket` wrapping a listening `AF_VSOCK` fd fails**, so accept with `accept4` by P/Invoke and wrap only connected fds, which then work with `SocketConnectionContextFactory`. Static binaries need `<DirectPInvoke Include="libc" />`. (The agent no longer uses Kestrel; the connected fds work as plain `Socket`s too.)
- A host half-close (`Shutdown(Send)`) on the vsock Unix socket reaches the guest as a full close. Don't rely on half-close.

### Verified by running it in the M8 spike on 2026-12-25

MacBook Air (M1), macOS 27.3.1. Details in `docs/decisions.md`, 2026-12-25 and 2026-12-26.

- A6: OpenVMM boots a Linux arm64 guest on Apple silicon with vsock and networking working, after our patch 0009 makes
  HVF deliver PCIe MSIs.
- A7: Linux can mount 9P with `trans=fd` over an accepted vsock socket. (No longer used: shares are virtio-fs, D5.)

## 4. Architecture

```
 .NET process
 ┌─────────────────────────────────────────────┐
 │ LinuxVm (public API)                        │
 │  ├─ ImagePipeline: pull → flatten → rootfs  │
 │  ├─ Agent calls ──────── frames ─────────┐  │
 │  ├─ IHostPlatform (Windows, Linux, macOS)│  │
 │  └─ IVmBackend → OpenVmmBackend          │  │
 └───────────│──────────────────────────────│──┘
             │ gRPC, Unix socket            │  vsock, over a Unix socket
 ┌───────────▼──────────────────────────────▼──┐
 │ openvmm (one child process per VM)          │
 │  serial · virtio vsock, net, fs, blk, rng   │
 └───────────│─────────────────────────────────┘
             │ WHP, KVM or Hypervisor.framework
 ┌───────────▼─────────────────────────────────┐
 │ Guest: our kernel                           │
 │  /init = agent (PID 1)                      │
 │  /rootfs = the Docker image; processes run  │
 │            chrooted into it                 │
 └─────────────────────────────────────────────┘
```

### Repository layout

```
src/MicroVM/                 public API, orchestration, agent calls
src/MicroVM.Hosting/         internal contracts (section 6) and the host platforms
src/MicroVM.Images/          registry, archives, layer flattening, rootfs writers
src/MicroVM.OpenVmm/         OpenVmmBackend, process control, generated client
src/MicroVM.Agent/           guest agent, Native AOT, linux-musl only
src/MicroVM.Protocol/        the agent protocol's frames and messages, used by host and agent
src/MicroVM.Debug/           other ways to boot, for debugging and tests: the agent's shell mode, the image in the
                             initramfs. Not packed; nothing in the library refers to it
src/MicroVM.Runtime.<rid>/   pack the runtime packages, win-x64, linux-x64, linux-arm64 and osx-arm64 (no code; build/RuntimePackage.targets)
build/                       build.cs (a Cake app: agent, kernel, openvmm, staged runtime, packages), upstream.cs (daily check for security fixes), LinuxBuild, analyzers
kernel/                      config fragments, version pin, the build script that runs in Linux, built kernels
third_party/openvmm/         vmservice.proto, VERSION, patches, the build script that runs in Linux, built binaries
tests/MicroVM.UnitTests/     no hypervisor needed
tests/MicroVM.VmTests/       need a hypervisor, tagged Category=Vm
tests/MicroVM.Fakes/         a fake VM as an app would write it: this project sees no internals, so the compiler proves it can
tests/Shared/                test helpers compiled into the test projects
tests/AotSmoke/              Native AOT publish check of the library; running it boots a VM
tests/Tools/                 single-file apps. The VM tests build and run vm-app.cs (a console app owning a VM) and
                             ctrl-c.cs (Windows Ctrl+C); run by hand: test-volume.cs (the exFAT volume for the non-NTFS
                             share tests), alloc-report.cs (allocations in a trace), start-time.cs, exec-speed.cs and
                             io-speed.cs (start times, command and disk speed, and the speed of every kind of call, of
                             staged runtimes compared)
samples/                     single-file apps (dotnet run samples/x.cs): run, shell, serve, http-client, redis, script, host-commands, convert
AGENTS.md                    working rules and commands for coding agents (`CLAUDE.md` points here)
skills/microvm-net/          the skill that teaches users' coding agents the package (README). The skills for work on this
                             repository are in .claude/skills
docs/                        SPEC.md (this file), decisions.md, test-runs.md, guide.md, how-it-works.md, building.md,
                             security.md
```

### Packages (M6, M7)

- **`MicroVM.NET`**, packed from `src/MicroVM`: `lib/net10.0` holds `MicroVM.dll` and the internal assemblies (Hosting, Images, OpenVmm, Protocol), which are not packages of their own. Its dependencies are their NuGet packages and **every** runtime package (`MicroVM.NET.Runtime.win-x64`, `.linux-x64`, `.linux-arm64`, `.osx-arm64`) at the same version, so `dotnet add package MicroVM.NET` is enough on any host, and an app built on one host runs on the other. Licence `MIT`.
- **`MicroVM.NET.Runtime.<rid>`**: `runtimes/<rid>/native/{openvmm.exe or openvmm, vmlinux (Image on arm64), init}`, `VERSIONS.txt`, and `licenses/` (kernel GPL-2.0 text, config, `SOURCE` and written source offer; OpenVMM's licence and patch list; `LICENSE`; `THIRD-PARTY-NOTICES.md`). No `lib` folder. Licence `MIT AND GPL-2.0-only`. About 20 to 25 MB each.
- NuGet copies the native files to `runtimes/<rid>/native/` next to the app on build and RID-agnostic publish (all RIDs), and into the app folder itself on `publish -r <rid>` (that RID only).
- **Execute permission.** NuGet on Linux and macOS extracted openvmm with the owner's execute bit (`rwxr--r--`) in our tests, but files that arrive another way may lack it. `UnixHost.StartContained` (Linux and macOS) adds it when the owner lacks it; if that fails, starting the VM fails with the file and the `chmod +x` command. `RuntimeAssets` looks only in `LinuxVmOptions.RuntimeDirectory` when it is set, else in both of those, then `microvm-runtime/` (the repository's samples and tests, which reference the projects and so never see the runtime package).
- **Native AOT and trimming.** The host assemblies are `IsAotCompatible`, so the trim and AOT analyzers run in the build and their warnings are errors. No reflection: JSON is read with source-generated `JsonSerializerContext` metadata or `JsonDocument`, and the gRPC and protobuf code is generated. `tests/AotSmoke` is published with `PublishAot` to check this end to end.
- `build/build.cs`, target `Pack`, stages every runtime and builds all five packages, and `MicroVM.NET`'s symbols package, into `artifacts/packages`. It sets `ContinuousIntegrationBuild`, so the assemblies and symbols name their sources `/_/src/…` instead of folders of the machine that built them. `--publish` also requires a clean, pushed commit and builds both agents from it, and puts the packages in a draft GitHub release. Pushing them to nuget.org and publishing that release are done by hand.

## 5. Public API

This is the v1 target. Everything else is `internal`. All configuration goes through these types: the library has no environment variables of its own. The usual ones of .NET apply: the proxy variables for registries, and `XDG_DATA_HOME` for the data folder on Linux.

```csharp
namespace MicroVM;

public sealed record LinuxVmOptions
{
    public required ImageRef Image { get; init; }
    public PullPolicy Pull { get; init; } = PullPolicy.IfMissing;

    /// <summary>For private images. null = pull anonymously. Not used for archives, nor for a cached image unless Pull asks the registry.</summary>
    public RegistryCredentials? RegistryCredentials { get; init; }

    /// <summary>The image cache. Created if missing, closed to other users. Never cleaned up by the library. null = in the user's local data folder.</summary>
    public string? ImageCacheDirectory { get; init; }
    public int Cpus { get; init; } = 1; // at most the kernel's CONFIG_NR_CPUS: 64, or 512 on arm64
    public int MemoryMb { get; init; } = 512; // from 128 to what the host has, checked before any download

    /// <summary>The main process's arguments, as after the image in docker run: they go to the entrypoint. null = the image's Cmd. Empty = none.</summary>
    public IReadOnlyList<string>? Command { get; init; }

    /// <summary>Replaces the image's Entrypoint, as docker run --entrypoint does, and drops its Cmd. null = the image's. Empty = none.</summary>
    public IReadOnlyList<string>? Entrypoint { get; init; }

    /// <summary>false = run no main process. Not with a Command or an Entrypoint.</summary>
    public bool StartMainProcess { get; init; } = true;
    public IDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }

    /// <summary>null = no network device.</summary>
    public NetworkOptions? Network { get; init; } = new();
    public IList<Share> Shares { get; init; } = new List<Share>();

    /// <summary>Functions of the app that programs in the guest run as commands.</summary>
    public HostCommandCollection HostCommands { get; init; } = [];

    /// <summary>Where the guest's writes to / and /tmp go. null = its memory.</summary>
    public TempDisk? TempDisk { get; init; }

    /// <summary>VT-x/AMD-V in the guest, for /dev/kvm. x64 hosts only; refused where HostCapabilities says no.</summary>
    public bool NestedVirtualization { get; init; }

    /// <summary>From boot until the main process has started. Excludes pulling and converting the image.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Folder with openvmm (openvmm.exe on Windows), the kernel (vmlinux; Image on arm64) and init. null = where the runtime package puts them.</summary>
    public string? RuntimeDirectory { get; init; }

    /// <summary>Debugging: extra kernel command-line arguments, one per item, after ours (e.g. "loglevel=7").</summary>
    public IReadOnlyList<string> KernelArguments { get; init; } = [];
}

public sealed record ImageRef
{
    private ImageRef(string value, bool isArchive);
    public string Value { get; }
    public static ImageRef FromRegistry(string reference) => new(reference, false);
    public static ImageRef FromArchive(string path) => new(path, true);
    public static implicit operator ImageRef(string reference) => FromRegistry(reference);
}

/// <summary>Whether a start by tag asks the registry what the tag points to, or uses the cached answer if there is one.</summary>
public enum PullPolicy { IfMissing, Always }

/// <summary>A login for one registry, sent only for its images and only when it asks. ToString leaves out the password.</summary>
public sealed record RegistryCredentials(string Registry, string Username, string Password);

public sealed record NetworkOptions
{
    public IList<PortForward> Ports { get; init; } = new List<PortForward>();
    public NetworkAccess Access { get; init; } = NetworkAccess.Public;
    /// <summary>Exceptions to Access: the first rule that matches decides.</summary>
    public IList<NetworkRule> Rules { get; init; } = new List<NetworkRule>();
    public string Cidr { get; init; } = "192.168.127.0/24";
}

public enum NetworkAccess { None, Local, Public, Full }

/// <summary>destination is an address or a CIDR range, IPv4 or IPv6. port and protocol: null = any.</summary>
public sealed record NetworkRule
{
    public static NetworkRule Allow(string destination, int? port = null, PortProtocol? protocol = null);
    public static NetworkRule Deny(string destination, int? port = null, PortProtocol? protocol = null);
    public bool IsAllow { get; }
    public System.Net.IPNetwork Destination { get; }
    public int? Port { get; }
    public PortProtocol? Protocol { get; }
}

public enum PortProtocol { Tcp, Udp }

/// <summary>Host port 0 picks a free port. Read the result from <see cref="LinuxVm.Ports"/>.</summary>
public sealed record PortForward(int HostPort, int GuestPort)
{
    public PortProtocol Protocol { get; init; } = PortProtocol.Tcp;
    public System.Net.IPAddress HostAddress { get; init; } = System.Net.IPAddress.Loopback; // IPv4 only
}

public sealed record Share(string HostPath, string GuestPath)
{
    public bool ReadOnly { get; init; }
}

/// <summary>
/// A disk image for the files a guest writes, deleted on dispose. One running VM at a time; the next VM sees what the
/// last one left.
/// </summary>
public sealed class TempDisk : IAsyncDisposable
{
    /// <summary>directory: where the file goes, under a name of its own. null = the library's data folder.</summary>
    public static Task<TempDisk> CreateAsync(long sizeBytes, string? directory = null, CancellationToken cancellationToken = default);
    public long SizeBytes { get; }
    public ValueTask DisposeAsync();
}

/// <summary>For a collection initializer. The handler's text is the output, its number the exit code.</summary>
public sealed class HostCommandCollection : IReadOnlyCollection<HostCommand>
{
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task<string>> handler);
    public void Add(string name, string description, Func<IHostCommandCall, CancellationToken, Task<string>> handler);
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task<int>> handler);
    public void Add(string name, string description, Func<IHostCommandCall, CancellationToken, Task<int>> handler);
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task> handler);
    public void Add(string name, string description, Func<IHostCommandCall, CancellationToken, Task> handler);
}

public sealed class HostCommand
{
    public string Name { get; }
    public string? Description { get; } // what --help prints; null = --help goes to the handler
}

public interface IHostCommandCall
{
    string Name { get; }
    IReadOnlyList<string> Arguments { get; }
    string WorkingDirectory { get; }
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    Task<string> ReadInputAsync(CancellationToken cancellationToken = default); // at most 16 MiB
}

/// <summary>The guest sees this message and exit code. Of any other exception it sees only that there was one.</summary>
public sealed class HostCommandException(string message, int exitCode = 1) : Exception
{
    public int ExitCode { get; } // 1 to 255
}

/// <summary>What is not set comes from the VM's options, then from the image. Can be used for any number of commands.</summary>
public sealed record ExecOptions
{
    public IDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    public string? WorkingDirectory { get; init; }
    public string? User { get; init; }
    /// <summary>A pseudo-terminal of this size, like docker exec -t. Its output comes on StandardOutput.</summary>
    public TerminalSize? Terminal { get; init; }
}

public readonly record struct TerminalSize(int Columns, int Rows);

/// <summary>What is null stays as it is on a file that exists. A new file is root's, mode 644.</summary>
public sealed record GuestFileOptions
{
    public string? Owner { get; init; } // as ExecOptions.User
    public UnixFileMode? Mode { get; init; }
}

public sealed record ExecResult(int ExitCode, string StandardOutput, string StandardError);

public enum VmState { Running, Stopped, Crashed }

/// <summary>The steps of a start, in order. One that has nothing to do is left out.</summary>
public enum VmStartStage { ResolvingImage, DownloadingImage, PreparingDisk, Booting, StartingMainProcess, Running }

public sealed record VmStartProgress // only the library creates one, so that properties can be added
{
    public VmStartStage Stage { get; }
    /// <summary>0 to 100, of this stage. null except for DownloadingImage and PreparingDisk.</summary>
    public int? Percent { get; }
    public long? DownloadedBytes { get; } // null except for DownloadingImage
    public long? DownloadBytes { get; } // all there is to download, without cached layers
}

public delegate void VmStartProgressHandler(VmStartProgress progress);

public sealed record HostCapabilities // only the library creates one, so that properties can be added
{
    public bool CanRun { get; }
    public string? Reason { get; }
    public bool NestedVirtualization { get; }
}

/// <summary>A running VM. Code that takes this can be tested without one.</summary>
public interface ILinuxVm : IAsyncDisposable
{
    VmState State { get; }
    IReadOnlyList<PortForward> Ports { get; }

    /// <summary>The image's own process. null when StartMainProcess was false.</summary>
    IVmProcess? MainProcess { get; }

    Task<ExecResult> ExecAsync(IReadOnlyList<string> command, ExecOptions? options = null, CancellationToken cancellationToken = default);
    Task<IVmProcess> StartProcessAsync(IReadOnlyList<string> command, ExecOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Like docker exec -it: this app's console, in raw mode, connected to a terminal in the guest.</summary>
    Task<int> RunInteractiveAsync(IReadOnlyList<string> command, ExecOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>A TCP server in the guest, on its 127.0.0.1 or else its ::1. Needs no forwarded port and no network device.</summary>
    Task<VmConnection> ConnectAsync(int guestPort, CancellationToken cancellationToken = default);

    /// <summary>A file in the guest, as root, up to 64 MiB into memory. It works in images without a shell.</summary>
    Task<byte[]> ReadFileAsync(string guestPath, CancellationToken cancellationToken = default);
    Task ReadFileAsync(string guestPath, Stream destination, CancellationToken cancellationToken = default);
    Task WriteFileAsync(string guestPath, ReadOnlyMemory<byte> content, GuestFileOptions? options = null, CancellationToken cancellationToken = default);
    Task WriteFileAsync(string guestPath, Stream content, GuestFileOptions? options = null, CancellationToken cancellationToken = default);

    Task StopAsync(TimeSpan? gracePeriod = null, CancellationToken cancellationToken = default);
}

public sealed class LinuxVm : ILinuxVm // and its members, public
{
    public static Task<LinuxVm> StartAsync(LinuxVmOptions options, VmStartProgressHandler? onProgress = null, CancellationToken cancellationToken = default);
    public static Task<LinuxVm> StartAsync(LinuxVmOptions options, CancellationToken cancellationToken);
    public static HostCapabilities GetCapabilities();
}

/// <summary>With a token but no options: vm.ExecAsync(["make"], token). As overloads in ILinuxVm they would make new() { User = "app" } ambiguous.</summary>
public static class LinuxVmExtensions
{
    /// <summary>With a limit of the caller's own. Here, so that it works on every ILinuxVm and ReadFileAsync(path, default) stays unambiguous.</summary>
    public static Task<byte[]> ReadFileAsync(this ILinuxVm vm, string guestPath, int maxBytes, CancellationToken cancellationToken = default);

    public static Task<ExecResult> ExecAsync(this ILinuxVm vm, IReadOnlyList<string> command, CancellationToken cancellationToken);
    public static Task<IVmProcess> StartProcessAsync(this ILinuxVm vm, IReadOnlyList<string> command, CancellationToken cancellationToken);
    public static Task<int> RunInteractiveAsync(this ILinuxVm vm, IReadOnlyList<string> command, CancellationToken cancellationToken);
}

public sealed class VmConnection : Stream
{
    /// <summary>For tests: a connection over any stream, which it disposes.</summary>
    public VmConnection(Stream stream, Func<CancellationToken, Task>? completeWrites = null);
    /// <summary>A TCP half-close: nothing more will be written. Reading goes on.</summary>
    public Task CompleteWritesAsync(CancellationToken cancellationToken = default);
}

public interface IVmProcess : IAsyncDisposable
{
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    Task SignalAsync(int signal, CancellationToken cancellationToken = default);
    Task ResizeTerminalAsync(TerminalSize size, CancellationToken cancellationToken = default);
    Task<int> WaitForExitAsync(CancellationToken cancellationToken = default);
}

public class LinuxVmException(string message, Exception? inner = null)
    : Exception(GuestText.Clean(message), inner);
/// <summary>Hypervisor missing, disabled or not permitted. The message says how to fix it.</summary>
public sealed class HostNotSupportedException(string message) : LinuxVmException(message);
public sealed class ImageException(string message, Exception? inner = null) : LinuxVmException(message, inner);
/// <summary>A command could not be started. The message says why.</summary>
public sealed class ProcessStartException(string message, int exitCode) : LinuxVmException(message)
{
    public int ExitCode { get; } = exitCode; // what a shell or docker run would return: 127, 126 or 125
}
/// <summary>The VM didn't start or stopped unexpectedly. Carries the last console output.</summary>
public sealed class VmFailedException(string message, string consoleTail) : LinuxVmException(message)
{
    public string ConsoleTail { get; } = consoleTail;
    public string CleanConsoleTail { get; } // through GuestText.Clean, for printing
}

public static class GuestText
{
    /// <summary>Removes escape sequences and replaces other control characters, except tabs and line ends.</summary>
    public static string Clean(string text);
}
```

Every public class is sealed, except `LinuxVmException`. The interfaces are there so that apps can fake a VM in their tests, not for other implementations: later versions may add members to them.

### Behaviour

- `StartAsync` returns when the agent is ready, network and shares are set up, and the main process has started. It does not wait for the application to be healthy.
- If `StartAsync` fails or is cancelled, no process, socket or temp file is left behind. If the main process can't start, the guest is shut down properly first, so a `TempDisk` stays clean.
- `onProgress` gets one report when a stage begins and one for each whole percent of a stage that can be measured. Stages and percentages only go up, also when a download is tried again. The stage is `DownloadingImage` until the last layer is in, although others are unpacked meanwhile, so `PreparingDisk` can begin above 0%. Its percentage counts bytes, with the same share for unpacking and for writing the disk (and for reading an archive), and is 100 only once the disk is complete. `Running` comes last, just before `StartAsync` returns. There is no stage for a failure: `StartAsync` throws.
- The calls to `onProgress` come one at a time and in order, on any thread, and none after `StartAsync` has ended. The start waits for them. What the handler throws ends the start, and `StartAsync` throws it unchanged. Starts that share a conversion all hear about it, and a slow or failing handler affects only its own start.
- The main process is the entrypoint followed by the command, with Docker's rules: `Command` replaces the image's Cmd only, and `Entrypoint` replaces its Entrypoint and drops its Cmd.
- The VM keeps running after the main process exits, so callers can still inspect it. It ends on `StopAsync` or `DisposeAsync`.
- `StopAsync` sends SIGTERM to every process in the guest, waits for the grace period (default 10 s), sends SIGKILL to what is left, syncs file systems and powers off. `DisposeAsync` does the same with a 2 s grace period and never throws.
- Cancelling `ExecAsync` kills that guest process and throws `OperationCanceledException`.
- A command that can't be started throws `ProcessStartException`. Its message says why, and its `ExitCode` is what `docker run` would return: 127 not found, 126 not executable, 125 setup failed. For the main process, `StartAsync` throws it. Once a command runs, every exit code is a normal result, 127 included.
- `ExecAsync` caps captured output at 16 MiB per stream and throws beyond that. Larger output needs `StartProcessAsync`.
- `ReadFileAsync` into memory stops at 64 MiB, or at the caller's `maxBytes`, and throws a `LinuxVmException`. The guest decides how long a file is, so its size isn't asked beforehand. Reading into a stream has no limit.
- If the VM dies, pending calls fail with `VmFailedException`, never hang. Reads and writes of a `VmConnection` fail with an `IOException` instead.
- An `IVmProcess` holds up to 1 MiB of unread output per stream, then the process waits. Output isn't lost when the reader is slow, also after the process has exited. Once the VM is stopping it holds 16 MiB, so what a process still writes arrives even if it is read only after the stop. The main process never waits: what doesn't fit is discarded.
- `ConnectAsync` fails with a `SocketException` when the guest refuses the connection. Once connected, every failure is an `IOException`, also when the VM dies, because code that uses a `Stream` expects that; the inner exception says more. It holds up to 1 MiB of unread data; then the server's writes wait, and the host's too. Once the VM is stopping it holds 16 MiB, so what a server still sends arrives even if the app reads it slowly, or after the stop. Disposing the connection closes it, and what was written before still arrives if the server reads it within 10 s.
- `WriteFileAsync` creates missing folders and overwrites a file in place, so it keeps its owner, mode and hard links. After a failure or a cancellation the file can hold a part of the content. Both file calls follow symlinks, inside the image, and `..` after a symlink is the parent of its target, as everywhere in Linux. They fail with a `FileNotFoundException` (also when the folder is missing), an `UnauthorizedAccessException`, or a `LinuxVmException` for any other reason.
- Host commands exist in the guest before its first process, in `/run/host/bin`, which comes first on the `PATH` of what the host starts. At most 64 run at a time in one VM; further programs wait. A handler's token is cancelled when its program ends or the VM stops. Stopping doesn't wait for a handler that ignores it, because the handler may be what stops the VM. An exit code outside 0 to 255 becomes 255, as Linux would turn 256 into a success. An unexpected exception says nothing about itself in the guest; its details go to `Trace`.
- Exception messages can quote the guest, an image or a registry, so they go through `GuestText.Clean`. `ConsoleTail` and process output are the guest's text as it came.

### Metrics

One `System.Diagnostics.Metrics` meter, `MicroVM`. Its name and the names, units and attributes below are public API: changing one breaks dashboards. They follow OpenTelemetry's [metric](https://github.com/open-telemetry/semantic-conventions/blob/main/docs/general/metrics.md) and [naming](https://github.com/open-telemetry/semantic-conventions/blob/main/docs/general/naming.md) guidelines, and use its attributes where they exist.

| Metric | Instrument | Unit | Attributes |
|---|---|---|---|
| `microvm.vm.start.duration` | Histogram | `s` | `container.image.name`, `microvm.image.converted`, `error.type` |
| `microvm.vm.start.phase.duration` | Histogram | `s` | `microvm.vm.start.phase`, `error.type` |
| `microvm.vm.active` | ObservableUpDownCounter | `{vm}` | |
| `microvm.vm.memory.limit` | ObservableUpDownCounter | `By` | |
| `microvm.vm.stops` | Counter | `{stop}` | `microvm.vm.stop.reason` |
| `microvm.exec.duration` | Histogram | `s` | `process.exit.code` or `error.type` |
| `microvm.exec.active` | ObservableUpDownCounter | `{process}` | |
| `microvm.image.download.size` | Counter | `By` | `server.address`, `server.port` |

- `microvm.vm.start.phase`: `image` (host checks, download, conversion), `create` (openvmm, as far as it hasn't started during `image`, and its devices), `boot` (to agent ready), `main_process` (left out when there is none). Together they are the whole start.
- `container.image.name` is registry and repository, without tag or digest. It is left out for archives. `microvm.image.converted` is false when the converted image was cached.
- `error.type` is an exception's full type name, only on failure. For an exec it can also be `killed`: its process was disposed before it exited, which is what cancelling `ExecAsync` does. A non-zero exit code is not an error.
- `microvm.vm.stop.reason`: `requested` (`StopAsync`, `DisposeAsync`) or `unexpected` (a crash, or the guest powered off by itself).
- Options rejected before any work aren't counted as starts. Exec metrics leave out the main process and file calls.
- Attributes never carry commands, environments, paths, tokens or VM names.

## 6. Backend contract

```csharp
internal interface IVmBackend
{
    // Host checks are IHostPlatform.CheckHost (below), not the backend's.
    // The VMM starts while the spec's image is still being prepared.
    Task<IVmInstance> CreateAsync(Task<VmSpec> spec, string? tempDiskPath, CancellationToken ct);
}

internal interface IVmInstance : IAsyncDisposable
{
    Task StartAsync(CancellationToken ct);
    Task<Stream> ConnectVsockAsync(uint port, CancellationToken ct);
    /// <summary>The guest's first connection to a vsock port on the host. Call before StartAsync.</summary>
    Task<Stream> AcceptVsockAsync(uint port, CancellationToken ct);
    /// <summary>A guest-subnet address that the NAT sends to hostAddress. Call after StartAsync.</summary>
    Task<System.Net.IPAddress> MapHostAddressAsync(System.Net.IPAddress hostAddress, CancellationToken ct);
    /// <summary>Completes when the guest halts or the VMM process exits.</summary>
    Task Halted { get; }
    /// <summary>After disposal: the VMM process is gone. False if it could not be stopped.</summary>
    bool Ended { get; }
    string ReadConsoleTail();
    /// <summary>The VMM's own log, for diagnostics.</summary>
    string ReadVmmLog();
    /// <summary>Each chunk of console output. Used by the VM tests.</summary>
    event Action<ReadOnlyMemory<byte>>? ConsoleOutput;
    Task WriteConsoleAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
}
```

```csharp
/// <summary>Everything that differs between host operating systems.</summary>
internal interface IHostPlatform
{
    /// <summary>HostCapabilities, plus why nested virtualization is off.</summary>
    HostCheck CheckHost();
    /// <summary>The runtime package for this host: win-x64, linux-x64, linux-arm64 or osx-arm64.</summary>
    string RuntimeId { get; }
    /// <summary>openvmm.exe or openvmm.</summary>
    string OpenVmmFileName { get; }
    /// <summary>The physical memory of this machine.</summary>
    long TotalMemoryBytes { get; }
    /// <summary>Creates a folder in the user's profile if it is missing. On Linux and macOS, closes it to other users, also if it was there. On Windows, profiles are private already, so it only creates the folder.</summary>
    void CreateUserDirectory(string path);
    /// <summary>Creates a folder anywhere if it is missing, closed to other users. One that exists keeps its permissions.</summary>
    void CreateClosedDirectory(string path);
    /// <summary>Creates a directory only the current user can access, with a short path. The caller deletes it.</summary>
    string CreatePrivateDirectory();
    /// <summary>A sparse file only the current user can open, deleted once this process and openvmm have closed it, and its path for OpenVMM.</summary>
    HostTempFile CreateTempFile(string directory, long size);
    /// <summary>Starts a process that dies when this process dies, however it ends, and can open tempFilePath. It gets only the environment variables that openvmm needs.</summary>
    System.Diagnostics.Process StartContained(System.Diagnostics.ProcessStartInfo startInfo, string? tempFilePath);
    /// <summary>OpenVMM's mount options for one share on this host.</summary>
    string GetShareMountOptions(string hostPath, bool readOnly);
    /// <summary>Checks a share's host path and returns it in full (section 10). Throws ArgumentException.</summary>
    string ResolveShareRoot(string hostPath);
    /// <summary>How to spell a share root for OpenVMM (on Windows the \\?\ form, for paths over MAX_PATH).</summary>
    string GetShareRootForVmm(string hostPath);
    /// <summary>A TCP socket that can bind an address exactly when openvmm's own can, to check forwarded ports.</summary>
    System.Net.Sockets.Socket CreateTcpSocket(System.Net.Sockets.AddressFamily family);
    /// <summary>Why a host port can't be bound, for the message. null when the error means nothing special here.</summary>
    string? DescribePortError(System.Net.Sockets.SocketError error);
    /// <summary>This app's console in raw mode, for a terminal in the guest. null when it isn't a console.</summary>
    IHostConsole? OpenRawConsole();
    /// <summary>Standard input as it is, read with a timeout.</summary>
    IHostInput OpenStandardInput();
}
```

`VmSpec` holds kernel path, initramfs path, kernel command line, CPUs, memory, nested virtualization, the image disk, the temporary disk, network, shares, a label for logs and nothing OpenVMM-specific.

### OpenVmmBackend

1. Create a private per-VM directory. Unix socket paths are limited to 107 bytes on Windows and Linux and 103 on macOS, so keep names short and fail clearly if the path is too long.
2. Start `openvmm --rpc path=<dir>/m.sock,transport=grpc --quit-on-stdin-eof` while the image is still being prepared, which it doesn't need before `CreateVM`. Of the app's environment it gets only the variables in `HostPlatformCommon`'s list, the same on every host. Capture its stdout and stderr. It closes stdout once the socket is open (or when it exits); connect then, once.
3. `CreateVM` with:
   - `direct_boot`: kernel, initramfs, command line `console=ttyS0 panic=-1 quiet` (`ttyAMA0` on arm64), then `microvm.tempdisk` with a `TempDisk`, then `initcall_blacklist=svm_init,vt_init` on x64 without `NestedVirtualization`, then `KernelArguments`
   - memory, processor count and `nested_virt`
   - `serial_config`: port 0 on `<dir>/c.sock`
   - `guest_power_actions`: shutdown, reset, crash and watchdog all `HALT`. **The default for reset is restart**, so without this a guest panic becomes a boot loop
   - `disable_vmbus = true`
   - `pcie`: root complex `rc0`, bus 0 and one per root port, `low_mmio` 64 MiB, `high_mmio` 1 GiB, and one root port for each of: vsock, rng, net, blk, the temporary disk and each virtio-fs share
4. Connect to the serial socket **before** `ResumeVM`, and keep the last 64 KiB as the console tail.
5. `ResumeVM`, then call `WaitVM` in the background to complete `Halted`. Also complete it if the process exits.
6. Shut down through the agent. Then `TeardownVM`, `Quit`, wait 5 s, kill the process, delete the directory. If `openvmm` hasn't closed its standard output yet, its sign that it listens, as when a start is cancelled early, it is killed at once: it has no VM, and can't be asked to quit.

### Windows host platform

- **Checks.** Give a message the user can act on for each: not Windows 11, not x64, virtualization disabled in firmware, or `HypervisorPlatform` turned off. For the last one include the exact command: `Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -All`, as admin, then restart. Detect it with `WHvGetCapability` from `WinHvPlatform.dll`, and handle the DLL being absent. Never change Windows features from the library.
- **Private directory.** `%LOCALAPPDATA%\microvm\r\<short id>`, with an ACL that grants only the current user, SYSTEM and Administrators, and no inheritance.
- **Default cache.** `%LOCALAPPDATA%\microvm` is created if missing. Windows profiles are private already, so the folder isn't given an ACL of its own.
- **Containment.** `openvmm` runs with `--quit-on-stdin-eof` (our OpenVMM patch 0002), the same as on every host: its stdin is a pipe only the library holds and never writes, so when the app ends, however it ends, `openvmm` reads EOF, tears the VM down and exits. No job object (see `docs/decisions.md`, "openvmm watches its own stdin").
- **Console.** Start `openvmm` with `CreateNoWindow = true`, so Ctrl+C in the user's terminal doesn't kill the VM before the library can shut it down.
- **Power throttling.** Turned off for `openvmm`, because Windows may slow down background processes without a window (see `docs/decisions.md`, "No power throttling for openvmm").
- **Share options.** `metadata` on volumes that support it, plus `ro` for read-only shares.

### Linux host platform

- **Checks.** x64 or arm64; `/dev/kvm` exists and this user can open it. If not, the message has the `usermod` command for the `kvm` group.
- **Private directory.** `r/<short id>` under `$XDG_DATA_HOME/microvm` or `~/.local/share/microvm`, mode 0700.
- **Default cache.** `$XDG_DATA_HOME/microvm` or `~/.local/share/microvm` is created if missing and closed to other users (mode 0700), also if it was there.
- **Containment.** `--quit-on-stdin-eof`, as on Windows. On Unix the patch also moves `openvmm` to its own process group, so a terminal's Ctrl+C reaches only the app. Don't use `PR_SET_PDEATHSIG`: it fires when the *thread* that started the child exits.
- **Share options.** Only `ro`, for read-only shares: modes and owners are the host files' own (section 10).

### macOS host platform

Most of it is the Linux platform's code (`UnixHost`, `UnixConsole`, `UnixStandardInput`), so the two behave alike.

- **Checks.** Apple silicon (Intel Macs aren't supported), macOS 13 or later, and Hypervisor.framework available (`sysctl kern.hv_support`). Nested virtualization: no.
- **Signature.** Hypervisor.framework serves only a binary signed with the `com.apple.security.hypervisor` entitlement. `build.cs` signs `openvmm` ad hoc with it when it builds it, and the runtime package carries that signed binary.
- **Private directory.** `r/<short id>` under `~/Library/Application Support/microvm`, mode 0700. Socket paths are limited to 103 bytes, not 107.
- **Default cache.** `~/Library/Application Support/microvm` is created if missing and closed to other users (mode 0700), also if it was there.
- **Containment.** `--quit-on-stdin-eof`, and its own process group, as on Linux.
- **Temporary disk.** The file loses its name at once, as on Linux. macOS has no `/proc/self/fd`, so `openvmm` inherits the descriptor: `StartContained` clears close-on-exec on that VM's temporary disk, and no other, while its `openvmm` starts, and the backend passes `/dev/fd/N`. APFS is sparse; FAT, exFAT and HFS+ volumes are refused with the same message as elsewhere.
- **Share options.** Only `ro`, as on Linux: modes and owners are the host files' own (section 10).

## 7. Image pipeline

1. **Resolve.** Follow the image index to `linux/amd64` or `linux/arm64`, matching the host. If there is no match, fail with the available platforms listed. An index can lead to another one, up to five in all, and its only entry may have no platform: then the image's config decides. `OciPlatform.FollowIndexesAsync` does this for registries and archives alike.
2. **Fetch.** Registry HTTP API over plain `HttpClient`. A 401 is answered as the registry asks: with a Bearer token, fetched anonymously or with the caller's login, or with the login itself (Basic). A login goes only to the registry it is for and the token server that names, and never unencrypted to another machine. Verify the SHA-256 digest and size of every blob before use; of one in the cache, whose digest was checked before it was stored, the size.
3. **Decompress** gzip and zstd layers to temporary, seekable tar files, up to 4 layers at a time (download included). They are deleted once the image is converted. An uncompressed layer is read from the cache as it is.
4. **Flatten.** Pass 1 reads headers in layer order and builds the final tree in memory. Pass 2 streams file contents from the winning layer into the rootfs writer.
5. **Write** through `IRootfsWriter`: `InitramfsWriter` in M1, `ErofsWriter` in M5.

Steps 2 to 5 run only when the converted image isn't cached. Starts of the same image in one process share one conversion. When the last of them is cancelled, it waits up to 10 s until the conversion has deleted its temporary files. The connections and tokens for registries are shared by the whole process, but a token only by starts with the same login. A registry that can't be reached, stops answering for 60 s, or answers 429 or 5xx counts as unavailable; a download that breaks off is tried 3 times.

### Flattening rules

- `.wh.<name>` deletes `<name>` from lower layers. `.wh..wh..opq` hides everything in that directory from lower layers, wherever in its layer the marker stands. Markers never appear in the output.
- A later layer replaces an entry of a different type, including a directory's whole subtree.
- Preserve mode (including setuid, setgid, sticky), numeric uid/gid, mtime, symlink targets, hard links and device nodes.
- Normalise paths. Reject any entry that resolves above the root. Never follow symlinks while merging.
- Implicit parent directories get mode `0755`, owner `0:0`.
- Skip global PAX headers. Limits (`ImageLimits`), checked before anything is read into memory: 2 million entries, 1 MiB per extended header and 256 MiB in all, paths of 4096 characters, 256 layers, 4 MiB per manifest, 16 MiB per config, and 20 GiB in all (section 11). Listing and writing the tree never recurse; whiteouts do, to a depth the path limit bounds.

### Initramfs format

- `cpio` newc, uncompressed. Two archives concatenated: ours first (`/init`, mount points and a few `/dev` nodes), then the image with every path under `/rootfs/`.
- Limits to document: newc file sizes are 32-bit, and extended attributes, including file capabilities, are lost.
- Memory: fail early with a clear message if `MemoryMb` is less than twice the rootfs size plus 128 MB.
- Since M5 only our archive is used in normal starts. Booting with the image in the initramfs is a debugging fallback in `MicroVM.Debug` (`WithInitramfsImage`; the EROFS comparison test uses it). Our archive creates `/rootfs` only when no image follows: a second `/rootfs` entry would replace the image root's mtime, because the kernel applies directory times oldest last.

### EROFS format (M5, the default)

- `ErofsWriter`: uncompressed EROFS with 4 KiB blocks, following `fs/erofs/erofs_fs.h` (GPL-2.0-only OR Apache-2.0) at the pinned kernel. Every inode is the 64-byte extended form. Files are flat: full blocks, plus the last partial block either inline after the inode or in a block of its own. Inline data never crosses a block boundary. Xattrs are all inline, with no shared xattr area or long prefixes.
- Layout: superblock, then file data in the order files arrive, so content streams from the layers; then directory blocks; then the metadata area. Root is nid 1, so no inode number is 0.
- The image's xattrs come from PAX `SCHILY.xattr.*` records, read as raw bytes (`System.Formats.Tar` decodes them as UTF-8, which breaks binary values such as file capabilities). Kept: `user.`, `security.`, `trusted.` except `trusted.overlay.`, and the POSIX ACLs.
- The host attaches the image read-only as virtio-blk with serial `microvm-rootfs`. The initramfs holds only the agent. The agent finds the disk by serial and mounts EROFS read-only at `/lower`, a tmpfs at `/rw`, and overlayfs on `/rootfs` (lower `/lower`, upper `/rw/upper`). It gives a new upper root the image root's owner, mode and mtime, because a merged directory shows the upper directory's.
- Writes go to the tmpfs and are lost when the VM stops. Memory needs no longer depend on the image size.
- With a `TempDisk`, the host attaches its file as a second virtio-blk disk with serial `microvm-temp` and adds the kernel argument `microvm.tempdisk`. The agent then mounts that disk at `/rw` in place of the tmpfs, and binds a folder of it to `/tmp`. `Ext4Formatter` writes the empty file system on the host: ext4 with 4 KiB blocks and no journal, 64 MiB to 8 TiB, following the kernel's documentation of the format. Uninitialised block groups keep it to a few blocks of real data. `e2fsck` checks it in the Docker tests.
- Cache: `rootfs/<image id>-erofs<format version>.img`, written under a temp name and renamed, and shared by VMs, which open it read-only. The agent initramfs is cached as `rootfs/agent<version>-<agent hash>.cpio`.

### Cache

`LocalApplicationData/microvm/` with `blobs/sha256/`, `refs/` (the manifest each tag resolved to, written once that image is complete), `tmp/` and `rootfs/` (names as above; the image id is the manifest digest, or the config digest for a `docker save` archive). `disks/`, beside them, holds the temporary disks that aren't given a folder. Write to a temp name, then rename. Must be safe with several processes. Flush blobs and converted images to disk before the rename, because they aren't checked again. An unreadable tag file is ignored, so those aren't flushed. A tag resolved before is used without asking the registry (`PullPolicy.IfMissing`, the default). With `Always`, tags are re-resolved on each start; if the registry is unreachable, or goes away before a moved tag's new image is complete, and the tag was resolved before, use the cached image and log a warning. A refusal (401, 403, 404) fails the start. Nothing is evicted.

`ImageCacheDirectory` moves all of this elsewhere, except `disks/` and the VMs' private folders (`r/`), which stay in the default place. The app cleans it up by deleting the whole folder while no VM uses it; the next start creates it again. What is inside is not a contract. The library deletes only its own temporary files, by their names (`microvm-<GUID>`), because the folder may hold other files. A missing folder is created closed to other users. One that exists keeps its permissions, because the app chose it; whoever can write to it decides what the VMs run. A cache is for one account: on Linux and macOS another one can't write to the folders the first made in it.

## 8. Guest

### Kernel

Use the **6.18** longterm kernel, supported upstream until December 2028, and pin an exact release. Build x64 first and keep the config split into shared and per-architecture fragments. Built in, no modules:

- Virtio: PCI, blk, net, vsock, rng, fs. No Hyper-V vsock driver, and no vsock loopback, through which guest users could reach the agent
- Transparent huge pages where a program asks for them (`madvise`; arm64 always)
- PCIe host bridge (ECAM), ACPI, MSI
- 8250 console
- initramfs, tmpfs, devtmpfs, EROFS, ext4, overlayfs, FUSE
- IPv4 and IPv6 stack, namespaces, cgroup v2, seccomp

Hardware a VM lacks is off on both architectures (`kernel/config/common.config`): DRM, sound, media, radios, USB, MMC, physical NICs and disks, firmware co-processors and Xen. KVM is off on arm64 but built into the x64 kernel, with TAP, vhost and nftables NAT for inner VMs (`kernel/config/x86_64.config`), for `NestedVirtualization`. With the option off the host passes `initcall_blacklist=svm_init,vt_init`, so KVM doesn't start; `kernel/build.sh` fails if those names disappear. The x64 `vmlinux` of 6.18.71-2, with KVM, is 31.5 MB.

For arm64 (`kernel/config/aarch64.config`): a flat `Image` with 4K pages, PL011 console, PSCI, generic ECAM PCIe, GICv3 with ITS and **GICv2m**, which OpenVMM uses for MSI when the host has no ITS (OpenVMM boots arm64 Linux with a device tree). The defconfig's SoC platforms and board drivers are off too, and so are software features that the x64 kernel doesn't have (btrfs, squashfs, eBPF programs, IPVS, VLAN and macvlan), so apart from what x64 has for inner VMs (KVM, vhost, nftables) an image finds the same ones on both: 17 MB instead of 70 MB. A 16K-page host (Raspberry Pi 5) runs the 4K-page guest.

Build on Linux, with the source on a Linux file system: a kernel tree doesn't unpack correctly on a case-insensitive one. `build/build.cs` (target `Kernel`) runs `kernel/build.sh` in a VM made by `build/LinuxBuild` with the released `MicroVM.NET` package.

`kernel/build.sh` takes the release tarball named in `kernel/VERSION`, checks its SHA-256 and its developer's signature (`kernel/gregkh.gpg`), merges `kernel/config/` over `defconfig` and `kvm_guest.config`, and writes the kernel, its config and the list of source files in it (`compiled-files.txt`) to `kernel/prebuilt/<version>-<build>/<arch>/`. The kernel itself goes to a GitHub release, the rest to git. `build/upstream.cs`, run daily by the workflow `upstream`, uses that list to tell which kernel CVEs concern us. `kernel/build.sh` fails if the final `.config` doesn't match `kernel/required.txt`, because `olddefconfig` drops options silently. USB is off, so USB/IP client support (`USBIP_VHCI_HCD`, section 12) isn't built in. The kernel is GPLv2: ship the exact config and a source offer with every release.

### Agent

PID 1, static C# binary, listening on vsock port 1024 (the agent protocol below).

Boot order: mount `/proc`, `/sys`, `/dev`; set up `/rootfs` (the image disk under an overlay, section 7, plus its own `proc`, `sys`, `dev`, `dev/pts`, `dev/shm`, `tmp` (on the temporary disk if there is one), and the links `/dev/fd`, `/dev/stdin`, `/dev/stdout` and `/dev/stderr` that images log through); create every thread pool thread the agent will need, because once the guest is out of threads a failure to create one would end PID 1; listen on vsock; connect to the host's vsock port 1025, where the library has listened since before the VM started, and wait for `Configure` on that connection.

- **Helpers.** The agent uses `System.Diagnostics.Process` to start *itself* once more (`/init --helper`), for everything that needs a process of its own: a command, which the helper becomes, or files to copy. Starting .NET takes longer than most of what follows, so two helpers always wait for a task, about 0.2 MB of memory each. The first two start while the VM boots, after the agent has connected to the host. One that is used is replaced when its call has been answered, or after 10 ms, so that it doesn't take the CPU from the call. A call that finds none waiting starts its own. The task is one frame on the helper's standard input: not the command line, which every user in the guest can read, and not its environment, so an image's `DOTNET_*` variables can't affect it. A shutdown kills the helpers that wait.
- **Starting processes.** A helper that gets a command is its launcher, and `ps` shows it as `launcher` until it has become the command:
  1. Parse the whole task first. Then `setsid`, with a terminal make it the controlling terminal and fds 0 to 2, `chroot("/rootfs")`, set the open file limit to the usual 1024, which a program may raise to 524288, `fchown` of fds 0 to 2 to the user (or a non-root user can't open `/dev/stdout`), `setgroups`, `setgid`, `setuid`, `chdir`, in that order. The three that change the user are raw system calls, for this thread only: musl's versions are slower, as they stop every thread, and `execve` ends the others anyway.
  2. Reset every signal to its default (.NET ignores SIGPIPE, for one) and unblock them all, then `execve` with the target's own argv and environment.
  3. On failure send the exit code and the reason to the agent: 127 (not found), 126 (not executable) or 125 (setup failed). They go through a pipe that the launcher opens close-on-exec. It also writes there when only `execve` is left to do, so the pipe closing after that means that `execve` succeeded, and closing without it that the launcher was killed or crashed (125). The agent sends `Started` only then. If `execve` says that a file which exists doesn't, the launcher reads its `#!` line or ELF header to name the missing interpreter or loader.

  What follows the task on standard input is the command's input, so the helper reads exactly the one frame. Never call `fork` from managed code.
- **Guest files.** A helper does the work of `ReadFile` and `WriteFile` too, as root: `setsid`, `chroot`, then it copies between the file and its standard streams. It gets the host's frames and answers with the agent's, which the agent passes on whole. After a file that went well it waits for the next, and up to two such helpers stay; after a failure or a cancelled call it ends. The agent itself never opens the file, because it has few threads, and a slow share, a full disk cache or a FIFO would block them. Killing the helper also ends a call that is stuck, and lets go of the temporary disk at shutdown. `ps` shows a busy one as `read-file` or `write-file`. Set the owner and the mode before the content.
- **Host commands.** `/host` in the agent's own root is bind-mounted read-only on `/run/host` in the image. That stops accidents, not root in the guest, which can remount it: the VM is the boundary (section 11). `/host/bin` has a hard link to `/init` for each command, and `/host/socket` is a Unix socket that everyone may use. `/init` under another name than its own (`/proc/self/exe`, so symlinks and `argv[0]` don't matter) is a host command, before it looks at any argument. It connects to the socket, and gets one of the connections to vsock port 1026 with `SCM_RIGHTS`. One agent thread, made at `Configure`, does this with blocking calls: accept a program, accept a connection, pass it on. So the two listen queues are the waiting programs and the idle connections, and a call's data never goes through the agent. The program uses plain blocking calls to start fast, and closes the connection by exiting.
- **Users and paths.** Resolve `User` (`name`, `uid`, `name:group`, `uid:gid`) from the image's `/etc/passwd` and `/etc/group`. Look up commands on the `PATH` from the final environment, inside the rootfs.
- **Environment**: image `Env`, then the VM's options, then the command's own; a default `PATH` and `HOME`, and `TERM` with a terminal, if missing. With host commands `/run/host/bin` goes first on the `PATH`.
- **Reaping and signals.** Leave reaping to .NET: as PID 1 it collects orphans, and `Process` reports exit codes. **Never call `waitpid` or register a SIGCHLD handler**, because they compete with the runtime. Use `PosixSignalRegistration` for SIGTERM. Send signals to the whole process group with `kill(-pid, …)`; each process is its own group because of `setsid`. If that returns `ESRCH`, the launcher hasn't reached `setsid` yet, so signal the pid itself.
- **Network**: set the address and route directly over netlink, and write `/etc/resolv.conf`, `/etc/hosts` and `/etc/hostname`. No DHCP client. As in Docker, every user may listen on ports below 1024 and ping (`ip_unprivileged_port_start`, `ping_group_range`). The files in `/etc` are written with `/etc` resolved inside the image, where it may be a symlink.
- **Links** in shared folders such as `/tmp` are protected as systemd does it (`fs.protected_symlinks`, `fs.protected_hardlinks`).
- **Clock**: set from the time in `Configure`.
- **Shutdown**: SIGTERM, grace period, SIGKILL, unmount shares and the temporary disk, `sync`, `reboot(RB_POWER_OFF)`. Unmounting the disk means flushing it, detaching it and then waiting, up to 10 s, until the device can be opened with `O_EXCL`: overlayfs keeps the file system alive until the last killed process is gone, whatever `umount` says. The host allows 60 s after the grace period for this instead of 10.

**Build.** `PublishAot`, `StaticExecutable`, `InvariantGlobalization`, RID `linux-musl-x64` or `linux-musl-arm64` (syscall numbers and `O_DIRECTORY` differ: `Native.cs` picks them by architecture). No ASP.NET: a plain console app that accepts vsock connections with `accept4` (A5), closes any that don't come from the host (CID 2), and serves each on its own task. Native AOT doesn't officially support cross-OS compilation, so build on Linux (`build/build.cs`, target `Agent`, in a VM made with the released `MicroVM.NET` package, so that no agent is needed to build one), using Microsoft's Alpine AOT SDK image for x64; arm64 is cross-compiled on x64 hosts in .NET's `cross-arm64-musl` build image (clang, lld and an arm64 musl sysroot), and built natively in the same SDK image on arm64 hosts (Raspberry Pi, Mac), which build only that agent. The kernel needs Linux too, so one build script does both. Record the binary size on each release: it is loaded into the RAM of every VM (3.8 MB on x64 with protocol 12; 11.7 MB with gRPC). `IlcDehydrate` and `PositionIndependentExecutable` are off, so that helpers and host commands start faster.

The chroot is for convenience, not security. **The VM is the security boundary.**

### Agent protocol

Hand-written frames, no code generation (`src/MicroVM.Protocol`). A frame is a little-endian `u32` length (of the type and payload), a `u8` type, then the payload. Integers are little-endian and fixed-size; a string (UTF-8) is a `u32` length and its bytes; a list is a `u32` count and its elements. A payload is at most 1 MiB. A frame with fields missing or bytes left over is an error.

A call has a vsock connection to itself while it lasts, and its first frame says which call it is. The host opens the connections, except the first: the agent connects to the host when it is ready, and `Configure` goes over that one. After `Configured`, `Exited` or `Closed`, the last frame of a call that ended as it should, neither side sends anything more for it, and the host may start its next call on the same connection. It keeps up to 8 for that. This doesn't apply to `HostCommand`.

```
Configure   once, before Exec    → Configured, or Error
  u32 protocol_version, i64 unix_time_nanos, string hostname,
  bool has_network [string address_cidr, string gateway, list<string> dns_servers,
                    list<string name, string address> extra_hosts (added to /etc/hosts)],
  list<u8 kind (1 = virtio-fs), string tag, string guest_path, bool read_only> mounts,
  bool kvm (nested virtualization: /dev/kvm must exist, opened to everyone),
  list<string> host_commands (their names)
Configured  u32 protocol_version, string agent_version

Exec        → Started, then Stdout/Stderr, last Exited; or only Exited, if it could not start; or Error
  list<string> argv, list<string name, string value> env, string cwd, string user,
  bool has_terminal [u32 columns, u32 rows] (a pseudo-terminal, set to UTF-8 input with IUTF8; its output comes as Stdout)
then, from the host: Stdin (raw bytes), CloseStdin, Signal (i32), Resize (u32 columns, u32 rows)
from the agent: Started (i32 pid), Stdout / Stderr (raw bytes), StdinTaken (u32 count: this many more Stdin frames written or discarded),
  Exited (i32 exit_code: 128 + signal when killed; string error: why the process could not start, else "")

Connect     u32 port             → Connected, then Stdout, last CloseStdout; or Disconnected; or Error
  a TCP connection to 127.0.0.1, or to ::1 if that refuses it
then, from the host: Stdin (raw bytes for the server), CloseStdin (half-close),
  OutputTaken (the host has everything up to CloseStdout or Disconnected), Close (the host's last frame)
from the agent: Stdout (raw bytes from the server), CloseStdout (the server half-closed), StdinTaken (as for Exec),
  Disconnected (i32 socket_error, a .NET SocketError; string message: the connection failed or broke),
  Closed (the answer to Close: the agent has every frame, and sends no more)

ReadFile    string path          → as Exec, without Started: the content comes as Stdout
WriteFile   string path, string owner ("" = keep, or root), bool has_mode [u32 mode (else keep, or 0644)]
                                 → as Exec, without Started: the content goes as Stdin, and CloseStdin ends it
  Exited 0 = done; else 127 not found, 126 not permitted, 125 anything else, and Stderr says why

HostCommand string name, list<string> arguments, string working_directory
                                 → Stdout/Stderr, last Exited
  on a connection to port 1026. The guest's program sends this, so the frames below go the other way than elsewhere
then, from the program: Stdin (raw bytes), CloseStdin
from the host: StdinTaken (u32 count: this many more Stdin frames wanted; the program sends none before the first),
  Stdout / Stderr (raw bytes), Exited (as for Exec, with no error)

Shutdown    u32 grace_period_ms  → ShutdownStarted, sent before powering off

Error       string message: the call failed or was refused
```

Closing an Exec connection before `Exited` kills the process group, also when only children of the exited process are left in it. Children left behind after `Exited` keep running, but their output pipes are closed. When children hold the output open, the agent sends `Exited` about 2 s after the exit, once all the process itself wrote is sent. Reject a mismatched `protocol_version` with a clear error. Chunks are at most 64 KiB; the library and the agent send 60 KiB, so that a frame fits in one vsock packet, except for the text that a host command's function returns, which goes out in chunks of 64 KiB. An Exec without input, and a WriteFile of at most 60 KiB, send their input and CloseStdin together with the first frame. Flow control for output is the socket's: a host that stops reading stops the agent's writes, so never buffer output without limit on either side. Input has a window instead: at most 16 Stdin frames may wait for their StdinTaken, which the agent sends for 8 at a time, so the agent can always read the connection, and Signal and a close get through to a process that doesn't read its input. Only the host closes connections, because one that the agent closes first can lose data still on its way. A stop closes those that are kept, so the agent sees which calls the host has all of.

`Connect` uses frames rather than raw bytes because OpenVMM passes a half-close by the host on as a full close. To end the call the host sends `Close`, and waits up to 5 s for `Closed` while it discards what still arrives. Then it keeps the connection for the next call, or closes it if `Closed` didn't come. After `Disconnected` or `Error` it sends no `Close` and just closes the connection. Without `Close`, a frame from the agent that meets the closed socket makes OpenVMM drop the connection together with the host's last frames. The agent then writes the input it holds, half-closes, and reads and discards what the server sends until the server closes too, for at most 10 s: closing a socket with unread data would reset the connection. It does the same if the host is just gone. When a write to the server fails, the agent sends `Disconnected` only after everything the server had sent, which may be its answer. A server that resets the connection without ending its side first gives `Disconnected` and never `CloseStdout`, also when Linux reported the reset to the agent's write and its read saw a normal end. A connection that Linux made to itself, because it picked the server's port as the source port, counts as refused. A stop gives output that is still on its way from a server that has exited 100 ms to reach the host (`OutputTaken`), and longer while it keeps moving: until 500 ms without any, at most 5 s. The agent sees that only when a buffer on the way has room again, which for a slow reader can take longer, so during a stop the host reads ahead, up to 16 MiB.

For `HostCommand` the host keeps four connections open that have no first frame yet, and opens another whenever a program uses one, up to 64 calls. The program closes the connection when it has read `Exited`; the host waits for that. If it closes earlier, the host cancels the handler. The host asks for 16 Stdin frames when the handler first reads, and for 8 more whenever it has read 8. The last chunk of a returned text and `Exited` go out in one write.

## 9. Networking

- Backend: OpenVMM virtio-net with `consomme`. Set `cidr`, `client_ip` (.2), `gateway_ip` (.1) and `net_mask` explicitly. DNS is the gateway, except with `Access = None`, which has none.
- Host port 0: the library picks a free port itself, because OpenVMM's gRPC API treats the port as fixed. Retry a few times if another process takes it first.
- A forwarded port reaches the guest's own address, so not a server that listens only on the guest's loopback: the host connects, and the connection then ends without data. `ConnectAsync` reaches those, through the agent (section 8). `Access` and `Rules` don't apply to it, as the host starts it.
- A host port already in use must fail `StartAsync` with the port number in the message, and a host address this computer doesn't have with the address. An IPv6 host address is refused with an `ArgumentException`.
- `Access` (`NetworkAccess`) sets what the guest can reach; the host enforces it with consomme's egress policy (our OpenVMM patch 0003). `None`: nothing, DNS included. `Local`: the host, the subnets it is connected to and private ranges, not the internet. `Public` (the default): the other IPv4 addresses. A network behind another router that uses public addresses counts as internet. `Full`: everything, IPv6 included. Forwarded ports work in every mode, including replies to a forwarded port's LAN clients. A refused TCP connection gets a reset; anything but `Full` refuses IPv6 and offers the guest no routable IPv6 address.
- `Rules` (`NetworkRule`) are exceptions to `Access`, enforced in the same place (patch 0007): the first rule that matches the address, port and protocol decides, and `Access` decides if none does. A rule with a port or protocol does not cover ping. `169.254.0.0/16`, where clouds serve credentials, is refused in every mode unless a rule of /16 or narrower allows it. Rules never apply to the host's loopback, `host.vm.internal`, DNS through the gateway or replies on forwarded ports. Allowing IPv6 needs `Full`.
- `Local` and `Full` map to `allow_host_local_access`, and the library asks consomme for a guest-subnet address that leads to the host's `127.0.0.1` (`CreateVirtualAddress`, which needs our OpenVMM patch 0001); the agent adds it to the guest's `/etc/hosts` as `host.vm.internal`. With `Public` or `None` the host's loopback is unreachable, even after a forwarded connection from `127.0.0.1` (consomme maps the host's loopback into the guest subnet for the replies). See `docs/decisions.md`, "NetworkAccess".

## 10. File shares

One PCIe `VirtioFs` device per share, with a unique tag. The agent mounts each tag at its guest path.

- Validate at start: host path exists and is a directory; guest path is absolute, not `/` and without `..`; no duplicate guest paths; with host commands, none at `/run`, or at or inside `/run/host`. Create missing guest mount points.
- Accept normal Windows paths, relative paths and long paths. Resolve to a full path before passing it on. On Windows, reject network and device paths. Linux and macOS have no such check: an NFS, CIFS or SMB mount is shared like any folder.
- Enforce read-only on the host with `ro`, as well as in the guest mount.
- Refuse new device files on every host, with EPERM (our OpenVMM patch 0018). The exception is 0:0 on Windows and Linux, which overlayfs uses for deleted files.
- Test what a guest can reach through symlinks, junctions and `..`. Record the results in `docs/decisions.md` and document anything reachable outside the shared folder. This doesn't block v1 (D16).
- Document for users:
  - Guest access runs as the host user who started the VM. Linux permissions are not enforced against the host.
  - Windows: with `metadata`, guest `chmod` and `chown` are stored as NTFS extended attributes on the user's files.
  - Linux: ownership and modes pass through to the host files, like `docker run -v`. OpenVMM calls the real `chmod` and `fchownat`. Files the guest creates belong to the host user, and the guest sees the host's uids and gids. A guest `chown` to another uid fails with EPERM unless the host process may change ownership (root or `CAP_CHOWN`). Storing guest owners in extended attributes, as on Windows, was considered and not done (2026-12-22): host tools would show a different owner than the guest, and it would be another OpenVMM patch. It could come later as a per-share option if a workload needs it.
  - Linux and macOS: host programs follow symlinks the guest creates in a share, so a guest can point one at any host path. Don't let host programs trust links in a folder the guest writes to (as with `docker run -v`).
  - macOS: as on Linux, ownership and modes are the host files' own, and the guest sees the host's uids (501 and up). New files take the folder's group, as BSD does. OpenVMM's virtio-fs reaches files there through our patch 0011, which hides macOS's own extended attributes from the guest. On FAT and exFAT, symlinks fail with "Operation not permitted", as on the other hosts, and the guest sees neither macOS's `._name` files nor its decomposed (NFD) spelling of names.
  - NTFS and APFS are case-insensitive by default, so two names differing only in case collide. Linux file systems are case-sensitive. APFS also treats the NFC and NFD forms of a name as one, and neither it nor NTFS takes names that aren't valid Unicode.
  - Windows: file times have 100 ns steps, and a time before 1970 reads as 1970.
  - The measured differences between the hosts are in `docs/decisions.md`, "How the three hosts differ, measured".
  - File-change notifications don't cross the boundary, so file watchers in the guest need polling.

## 11. Security

Trust model for v1: the caller trusts the image and the code that runs in the guest. The VM still isolates mistakes, but **v1 must not be described as safe for untrusted code**. The README, `docs/security.md` and the skill state what is protected and what isn't, and leave it to the reader what to use the package for (decided 2027-01-02).

Required in v1, because these protect against bugs, corrupt downloads and other local users:

- Sockets live in the private directory. Anyone who can open the vsock socket can run commands as root in the guest.
- Verify digests before parsing. Cap manifest, config and total uncompressed size (20 GiB; fixed for now, an option may come later).
- Reject malformed layers and agent messages with a clear error. Never use guest-supplied strings as host paths.
- Never log environment values.
- Host commands (section 5) are the only thing the guest can start on the host. Cap how many run and how much text one reads.

### Before supporting untrusted code

Don't build these in v1. Don't make choices that would rule them out either.

- Block guest access to the LAN and the host (section 9): done early, as `NetworkAccess` (default `Public`)
- Close every share escape found in section 10
- Test what a hostile guest can send to the devices: done for the shares (patch 0017); the network, vsock, disk and console devices are left
- Fuzz the layer parser and the agent protocol
- Limit CPU, disk and network use per VM
- Get an outside security review

A restricted process for `openvmm` is not on this list. The app and `openvmm` count as one program with the same rights, and whoever runs the app limits them (`docs/security.md`; decided 2026-12-24).

## 12. Later: devices

Keep out of the public API until they work.

- **PCI**: Linux hosts only, through VFIO. The host device must be bound to `vfio-pci`.
- **USB**: USB/IP over vsock. `usbipd-win` is an existing Windows server.
- **Serial ports**: relay over vsock through the agent.

## 13. Milestones

Finish each one, including its tests, before the next. All of phase 1 runs on Windows 11 x64.

Within phase 1, work that needs a real Windows hypervisor comes first (M0 to M4). M5 and most of M6 are ordinary code that can be developed and unit-tested on any OS.

### Phase 1: Windows

#### M0: prove the assumptions (throwaway code in `spikes/`, removed after M6; last in commit `c875f6c`)

1. Check the host: Windows 11 x64, `HypervisorPlatform` enabled, Docker or WSL2 available for Linux builds.
2. Get OpenVMM: use the prebuilt `x64-windows-openvmm` CI artifact first, and record its commit. Boot the test kernel and initrd from the command line to a shell.
3. Do the same from C# over gRPC: create, resume, wait, quit. *(A1, A2)*
4. Connect to a guest program over vsock and exchange bytes. *(A3)*
5. Forward a host port to a guest web server with virtio-net and consomme. *(A3)*
6. Mount a virtio-fs share. Try read, write, `chmod`, symlinks and `ro`. *(A4)*
7. Run a static Native AOT gRPC echo service in the guest and call it over vsock. Record its size and time to first reply. *(A5)*

If the test kernel lacks a driver, build our own kernel now instead of working around it.

**Gate.** If 2 to 6 pass, pin the OpenVMM commit, vendor its proto, and script a reproducible build of the same commit. If one fails, try `openvmm-v0.6.0` and the latest `main`, then stop and report to the owner.

Write results, versions and exact commands in `docs/decisions.md`.

#### M1: boot a Docker image
Kernel build, image pipeline, `InitramfsWriter`, `OpenVmmBackend`, Windows `IHostPlatform`, and a temporary shell init.
- [x] A console sample boots `alpine` from a registry and from a `docker save` file to a shell prompt
- [x] Flattening matches `docker export` for `alpine`, `debian:stable-slim` and `nginx:alpine`: same paths, types, modes, owners, link targets and content hashes, ignoring files Docker injects such as `/.dockerenv`
- [x] Ending the .NET process from Task Manager leaves no `openvmm` process
- [x] With `HypervisorPlatform` off, the error says how to turn it on
- [x] The built kernel is stored as a versioned artifact, so later work doesn't need to rebuild it

#### M2: agent, exec and lifecycle
The section 5 API without networking and shares.
- [x] `ExecAsync(["sh","-c","echo out; echo err >&2; exit 3"])` returns exactly that
- [x] 100 MB through stdin and back matches by hash, with bounded memory on both sides
- [x] 50 concurrent execs succeed
- [x] Cancellation leaves no guest process; orphaned guest processes are reaped
- [x] A named non-root `User` gets the right uid, gid and supplementary groups
- [x] `yes | head -1` ends normally, which proves SIGPIPE was reset
- [x] A guest kernel panic gives `VmFailedException` with the panic text in `ConsoleTail`
- [x] 100 start/stop cycles leak no processes, handles or temp files
- [x] Ctrl+C in a console app shuts the VM down cleanly

#### M3: networking
- [x] The nginx sample answers on `http://127.0.0.1:8080`, and is not reachable from another machine
- [x] The default loopback binding causes no Windows Firewall prompt
- [x] The guest resolves DNS and downloads over HTTPS
- [x] TCP and UDP forwarding, port 0, port-in-use error, and `Network = null` are tested

#### M4: file shares
- [x] One test suite, written to be reused on other hosts, passes: create, read, write, rename, delete, symlinks, `chmod`, large files, 10,000 small files, Unicode names
- [x] Read-only shares can't be modified even by guest root remounting them read-write
- [x] Windows cases pass: paths over 260 characters, files locked by another process, names invalid on Windows, a non-NTFS volume
- [x] The escape tests in section 10 are done and the results recorded

#### M5: EROFS and caching
Managed writer for uncompressed EROFS with xattrs; read-only virtio-blk disk; tmpfs overlay.
- [x] Images pass `fsck.erofs`, and mount with content identical to M1's output
- [x] `ping` works as a non-root user in an image that uses file capabilities
- [x] A 1 GB image starts with 512 MB of memory
- [x] A second start of the same image skips conversion

If a managed writer proves too costly, stop and propose alternatives.

#### M6: Windows release
- [x] `MicroVM.NET` contains all managed assemblies. `MicroVM.NET.Runtime.win-x64` contains `openvmm`, the kernel and the agent
- [x] A new console project on a clean Windows 11 machine works with only `dotnet add package`, once `HypervisorPlatform` is on *(passed on a development machine with a new project, empty caches and a new user profile, and by the owner on a second machine: see `docs/test-runs.md`)*
- [x] It works for a standard user without admin rights
- [x] Package licences are right: `MIT` for `MicroVM.NET`, and `MIT AND GPL-2.0-only` for the runtime package, because it contains the kernel. Third-party notices, the kernel config and the source offer are included
- [x] The README states what the library does not protect against (section 11)
- [x] An app using `MicroVM.NET` can be published with Native AOT (`PublishAot`) with no trim or AOT warnings, and the published app runs VMs (`tests/AotSmoke`; CI publishes it and runs it in the VM jobs)

### Phase 2: Linux

#### M7: Linux x64, then arm64
- [x] Linux `IHostPlatform` on KVM, with openvmm stopping itself when its parent dies (patch 0002, `--quit-on-stdin-eof`, in place of a supervisor), tested by killing the parent with SIGKILL
- [x] All phase 1 VM tests pass on KVM, and run in CI (the `vm-kvm` job, started by hand)
- [x] `MicroVM.NET.Runtime.linux-x64` works from the package, including execute permission, which NuGet may not keep
- [x] arm64 kernel and agent; console is `ttyAMA0` and the kernel format is `Image`

### Phase 3: macOS

#### M8: macOS arm64
Start with a spike for A6 and A7, then stop and report before building.
- [x] Signed OpenVMM build and macOS `IHostPlatform`
- [x] virtio-fs shares on macOS through OpenVMM patch 0011 (D5); it never follows symlinks out of the share, and its tests pass on every host
- [x] `MicroVM.NET.Runtime.osx-arm64` works from the package, signature and entitlement included
- [x] All VM tests pass, including the shared file-share suite

## 14. Testing

- **Unit tests** need no hypervisor: flattening, cpio, EROFS, option validation. Run them on Windows, Linux and macOS, so shared code stays portable (CI does on each push and pull request, except for changes to documents alone). Generate tar fixtures in code; use golden files sparingly.
- **VM tests** are tagged `Category=Vm`. They skip with a reason when `GetCapabilities().CanRun` is false, except in jobs that expect a hypervisor, where a skip is a failure.
- **VM tests in CI.** GitHub calls nested virtualization on its hosted runners unsupported and experimental. They work there: the `vm` job uses WHP on Windows and `vm-kvm` uses KVM on Ubuntu, both started by hand. CI has no arm64 KVM, so those tests run on a Raspberry Pi 5, and macOS ones on an Apple silicon Mac, by hand. Record local runs with the date, host and result in `docs/test-runs.md`.
- **Chaos tests** make many random calls at once over connections that split the data at odd places and, in some runs, are lost. They check every result and that nothing is left behind, neither on the host nor in the guest. A call may fail only if a connection that it used itself was lost, and data that ends too early as if it were whole is always a failure. `ChaosTests` does it with every kind of call in a real VM. `ConnectChaosTests` runs the host's code against the agent's in one process, without a VM, so CI does it on each push (Linux only). They run for a few seconds with a fixed seed; longer runs and other seeds are for changes to the protocol, the agent's calls or the host's side of them.
- Every VM test has a timeout. A `VmFailedException` writes its console tail into the test's output, and a backend failure's message ends with OpenVMM's last log lines.

## References

- OpenVMM: <https://github.com/microsoft/openvmm>, gRPC guide at `Guide/src/reference/openvmm/management/grpc.md`, API at `openvmm/openvmm_ttrpc_vmservice/src/vmservice.proto`
- OpenVMM on Windows: `Guide/src/dev_guide/getting_started/windows.md` and `running_from_wsl.md` in the same repo
- OCI image spec, layer rules: <https://github.com/opencontainers/image-spec/blob/main/layer.md>
- .NET Native AOT cross-compilation: <https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile>
- Initramfs format: <https://docs.kernel.org/driver-api/early-userspace/buffer-format.html>
