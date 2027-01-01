# Decisions and results

Dated entries, newest last. Changes to a decision in `docs/SPEC.md` section 2 must be recorded here.

## 2026-12-21: M0 results

All M0 steps were run on the owner's machine:

- Windows 11 Home, build 26300, x64, AMD Ryzen 9 5900HS, 40 GB RAM
- Virtualization enabled in firmware. `WHvGetCapability(WHvCapabilityCodeHypervisorPresent)` returns 1, so `HypervisorPlatform` is on
- .NET SDK 10.0.400, Rust 1.100.1 (MSVC), Visual Studio 2026 Community with C++ tools, Docker Desktop 29.7.2, WSL2 Ubuntu 26.04 (no build tools installed)

### OpenVMM version

| | |
|---|---|
| Binary | CI artifact `x64-windows-openvmm`, run 50183106270 (OpenVMM CI, `main`, 2026-12-17) |
| Commit | `ea38b80128a452a59406815d2c9ae8f880e263b8` ("vhdx: Unsafe audit (#5580)") |
| `--version` | `openvmm 0.7.0+gea38b8012.dirty` |
| Test kernel | `openvmm-test-linux-6.18.x86_64.0.3.0-198.tar.gz` from the `microsoft/openvmm-deps` release `0.3.0-198`, the version pinned in this commit's `flowey/flowey_lib_hvlite/src/_jobs/cfg_versions.rs`. Its `vmlinux` was used. |
| Test initrd | `openvmm-test-initrd.x86_64.0.3.0-198.tar.gz`, same release. Busybox; drops to a shell. |

The pin is in `third_party/openvmm/VERSION`, and the proto at that commit is vendored as `third_party/openvmm/vmservice.proto`. CI artifacts expire after about 90 days (this one around 2027-03-17), so `third_party/openvmm/build.ps1` rebuilds the same commit from source. (Since then: `dotnet run build\build.cs -- --target=OpenVmm`; see "Build scripts and test tools are single-file C# apps". The pin moved to `ef9ac005` on 2026-12-24; see `docs/test-runs.md`.)

The commit is 0.7.0, not the `openvmm-v0.6.0` tag that `docs/SPEC.md` section 3 was read from. The gRPC API changed a lot between them (see "API differences" below). Everything was read and tested against `ea38b801`.

### Results

Spike code: `spikes/` (`m0-cli-boot.ps1`, `M0.Spike` on the host, `M0.Guest` and `M0.GrpcGuest` in the guest, `build-guest.ps1`), with `third_party/openvmm/fetch.ps1` for OpenVMM's test kernel. Removed once M6 was done; the last commit that has them is `c875f6c`.

| Step | Assumption | Result |
|---|---|---|
| 1. Host check | | Pass. See machine above. |
| 2. CLI boot of the test kernel + initrd to a shell | | **Pass.** `~ #` prompt about 0.37 s of guest time after start. |
| 3. Same from C# over gRPC: create, resume, wait, quit | A1, A2 | **Pass.** openvmm up and answering gRPC in 182 ms; CreateVM 240 ms; shell 1.15 s after process start. `poweroff -f` → WaitVM returns; `PropertiesVM` reports `state=Halted halt_reason=PowerOff`; TeardownVM + Quit → exit code 0. The guest sees a PCIe root port and the device behind it (`0000:00:00.0`, `0000:01:00.0`). |
| 4. Bytes over vsock to a guest program | A3 | **Pass.** `CONNECT 1234` → `OK`; 16 MiB echoed with matching SHA-256 at ~512 MB/s counting both directions. A port with no listener fails the handshake at once. |
| 5. Host port → guest web server, virtio-net + consomme | A3 | **Pass.** `GET http://127.0.0.1:<port>/` returned the guest's page. The host listener is bound to `127.0.0.1` only. Guest DNS (`nslookup example.com` via the gateway) and outbound HTTP work. |
| 6. virtio-fs share of an NTFS folder | A4 | **Pass.** Read, write, rename, `chmod` and `chown` (persisted with `metadata`), symlinks, `mkfifo`. `ro` blocks writes, and still does after `mount -o remount,rw` by guest root. |
| 7. Static Native AOT gRPC echo in the guest, over vsock | A5 | **Pass** with a workaround (below). Binary 10.8 MiB; server listening 80 ms after launch; first reply 103 ms after launch; RSS 28 MB; 200 sequential unary calls in 76 ms; 50 concurrent in 3 ms; 16 MiB bidi stream in 108 ms with matching hash. |

No Windows Firewall prompt appeared while forwarding to `127.0.0.1` (confirmed by the owner, who watched the screen). M3 still has to test this formally.

Not checked in M0: Unicode file names over virtio-fs (busybox `ls` printed `?` for non-ASCII bytes, which may be busybox escaping rather than a share problem); UDP forwarding. These belong to M3 and M4.

### Findings that affect the design

1. **A listening `AF_VSOCK` socket can't be accepted through `Socket`.** `new Socket(new SafeSocketHandle(fd))` wrapping a bound, listening vsock fd throws "You must call the Bind method before performing this operation" on `AcceptAsync`. .NET can't read the local address of an unknown family. Accepting with `accept4` by P/Invoke on a dedicated thread, then wrapping each *connected* fd in `Socket`, works: sends, receives and Kestrel's `SocketConnectionContextFactory` all behave. The agent's Kestrel listener must do this (it does: `src/MicroVM.Agent/VsockTransport.cs`). (Since protocol 5 the agent has no Kestrel.)
2. **A static AOT binary can't `dlopen` libc.** P/Invokes to `"libc"` fail with `DllNotFoundException: Dynamic loading not supported`. Add `<DirectPInvoke Include="libc" />` to bind them at link time.
3. **A host half-close doesn't survive the vsock relay on Windows.** After `Shutdown(Send)` on the host's Unix socket, the guest gets a full close and its next send fails with `EPIPE`. In `vm/devices/virtio/virtio_vsock/src/connections.rs`, the relay sets the guest's *receive* shutdown when it sees the host socket as closed. The agent protocol must not rely on half-close. gRPC over HTTP/2 doesn't.
4. **`Grpc.Tools` code generation fails in the Alpine SDK image**, because its bundled `protoc` is a glibc binary. Installing `gcompat` in the build container fixes it.
5. **Serial over a Unix socket works**, connecting after CreateVM and before ResumeVM, as section 6 says.
6. Console automation: the guest's tty wraps echoed input at 80 columns. Markers to wait for must not appear in the echoed command (the spike uses `echo STEP""-END`). This only matters for tests that drive a shell; the agent replaces the shell in M2.

### API differences from `docs/SPEC.md` section 3 (read at `ea38b801`)

- **Direct boot on x64 accepts `bzImage` too**, according to `Guide/src/reference/devices/firmware/linux_direct.md`. Only `vmlinux` was tested. We keep using `vmlinux`.
- **`PropertiesVM` returns `halt_reason`** when the VM is halted (`PowerOff` was seen). `WaitVM` itself still returns nothing.
- `GuestPowerActions` defaults: shutdown HALT, reset **RESTART**, crash HALT, watchdog **RESTART**. Set all four to HALT, as section 6 already says. There is a new `GUEST_POWER_ACTION_EXIT` that exits the VMM with a code; we don't use it.
- Virtio devices, including virtio-fs, are declared as `VirtioDevice` behind a `PciePort` in `VMConfig.pcie`. `DevicesConfig.virtiofs_config` still exists, but we use the PCIe form.
- Serial port config is `SerialConfig.ports[{port, socket_path, connect}]`. A path starting `//./pipe` is a named pipe; anything else is a Unix socket.
- virtio-fs mount options (`vm/devices/support/fs/lxutil/src/lib.rs`, `LxVolumeOptions::from_option_string`), separated by `;`: `ro`, `metadata`, `case=dir|off`, `uid`, `gid`, `default_uid`, `default_gid`, `mode`, `umask`, `fmask`, `dmask`, `symlinkroot`, `xattr`, `sandbox`, `sandbox_disallowed_extensions`. Bad values are logged as warnings rather than rejected, so the library must validate its own options.
- `VirtioFs.windows_options.user_token_name` lets virtio-fs access files with another user's token. Not needed for v1.
- `ConsommeBackend.internal_dns` (default true) selects consomme's DNS on the gateway. `ModifyResource` can add and remove forwarded ports on a running VM.
- `VirtioVsock.guest_cid` defaults to 3.
- The `--rpc` server logs to stderr (`listening transport=grpc path=...`); stdout stayed empty.

### Proposed spec corrections

Section 3 is updated to match the above: the version is 0.7.0 at `ea38b801`, A1–A5 are verified, and the facts that changed are noted. **No decision in section 2 changes.**

### Gate

Steps 2 to 6 pass, and 7 passes too, so the gRPC agent protocol stays (no fallback needed; superseded on 2026-12-23, see "The agent protocol is hand-written frames, not gRPC"). Pinned commit and vendored proto: done. Reproducible build: `third_party/openvmm/build.ps1` built the same commit from source on this machine in 4 min 12 s (release profile, no extra features; `--version` reports `0.7.0+gea38b8012`, without CI's `.dirty`). All five M0 spike commands (`boot`, `vsock`, `net`, `fs`, `grpc`) pass with the source-built binary too.

The owner agreed to start M1 on 2026-12-21.

## 2026-12-21: `src/MicroVM.Hosting` project

Section 4's layout has no home for the internal contracts (`IVmBackend`, `IVmInstance`, `VmSpec`, `IHostPlatform`). `MicroVM` must reference `MicroVM.OpenVmm` to create the backend, so the contracts can't live in `MicroVM` without a reference cycle. They go in a new internal project, `src/MicroVM.Hosting`, with the Windows host platform. `MicroVM.Images` likewise throws an internal exception that `MicroVM` wraps in the public `ImageException`. No section 2 decision changes.

## 2026-12-21: M1 implementation notes

- **Runtime files.** The library looks for `openvmm.exe`, `vmlinux` and `init` in `MICROVM_RUNTIME_DIR`, then `runtimes/win-x64/native` next to the app (the NuGet layout for M6), then `microvm-runtime/` next to the app. `build/stage-runtime.ps1` gathers the pinned files into `artifacts/runtime/win-x64/`, and `build/DevRuntime.targets` copies them into sample and test output. (Since then: `LinuxVmOptions.RuntimeDirectory` replaced the variable, see "No environment variables in the library"; `build/build.cs --target=Stage` replaced the script.)
- **Temporary shell launcher.** `ShellVm` (internal, visible to the Shell sample and VM tests) boots an image with the agent's shell mode and exposes the serial console. M2 replaces it with `LinuxVm.StartAsync`, which throws `NotImplementedException` until then.
- **Memory check.** Before booting, `MemoryMb` must be at least 2 × rootfs size + 128 MB, because the initramfs is held twice while the kernel unpacks it (D8). Otherwise it fails with a message giving the required size. (Since M5 this counts the image only for the initramfs fallback; see "M5 EROFS".)
- **Agent publish is conditional.** `PublishAot` and `StaticExecutable` are set only for `linux-musl` RIDs. That way a plain `dotnet build` on Windows doesn't restore the ILCompiler package. On this machine's SDK, that package (10.0.11) is flagged by NU1903 for GHSA-p3jp-9v83-76w9; the issue is fixed in 10.0.14. The agent is published in the `sdk:10.0-alpine-aot` container, whose SDK is 10.0.405 and not affected. The owner updated the local SDK to 10.0.405 the same day; restoring the agent for `linux-musl-x64` no longer reports NU1903.
- **No `poweroff` in `debian:stable-slim`.** VM tests power off with `poweroff -f` only where the image has it; otherwise disposing tears the VM down. The M2 agent will handle shutdown itself.

## 2026-12-21: The kernel is committed to the repository

The owner decided to commit the built kernel, because the runtime NuGet package (M6) has to include it. `kernel/build.ps1` writes `kernel/prebuilt/<version>-<build>/<arch>/`, which holds `vmlinux`, `config`, `SHA256SUMS` and `SOURCE`. The version folder means a new build is a new folder, not an overwrite. Bump `build=` in `kernel/VERSION` whenever the config or the build script changes. (Since then: `dotnet run build\build.cs -- --target=Kernel` builds it, the arm64 kernel is `Image`, not `vmlinux`, and since 2026-12-31 both are in GitHub releases, not in git.)

- `vmlinux` is stripped (`strip --strip-all`): 43,645,824 bytes, down from 50,638,304, which is under GitHub's 50 MiB warning size. The ELF symbol table isn't loaded at boot. Panics are still symbolized from the kernel's built-in kallsyms. The unstripped image goes to `artifacts/kernel/.../vmlinux.debug`, which isn't committed.
- The build identity is fixed (`KBUILD_BUILD_TIMESTAMP`, `_USER`, `_HOST`), so a rebuild doesn't change the binary just because of the build time or machine. A bit-for-bit reproducible build has not been checked.
- `.gitattributes` marks `kernel/prebuilt/**/vmlinux` as binary, because `kernel/**` is otherwise LF text.
- Each new kernel adds about 42 MB to the history permanently. If rebuilds become frequent, move `kernel/prebuilt` to Git LFS or to release assets.

First committed build: `6.18.70-2`, vmlinux sha256 `c950d3a41f8b58d286eeee580517fb1b7c14b2c2b3422cd2888fc42c30191c40`. Its only change from `-1` is the stripping and the fixed build identity; the config is identical.

## 2026-12-21: Tag resolution doesn't count as a pull

The first full M2 VM run hit Docker Hub's anonymous pull limit (429 TOOMANYREQUESTS) and failed 25 of 26 tests. Every start re-resolved the tag with a manifest GET (section 7), and Docker Hub counts manifest GETs against the limit but not HEADs, so the 100-cycle test used up the allowance on its own.

- A tag is now resolved with `HEAD /v2/<repo>/manifests/<tag>` first. If `Docker-Content-Digest` names a manifest that is already in the blob store, that manifest is used and no GET is sent. Otherwise, or if the registry doesn't send the header, the manifest is fetched as before.
- A 429 or 5xx reply is treated like an unreachable registry: if the tag was resolved before, the cached manifest is used and a warning is logged. Without a cached tag, the error is reported as before.

This refines section 7 ("tags are re-resolved on each start"): tags are still re-resolved every time, only more cheaply. No section 2 decision changes. (Since then: only with `LinuxVmOptions.Pull = Always`; see "Changes after the correctness, security and performance reviews".)

## 2026-12-21: M2 implementation notes

- **Device nodes in the base initramfs.** The static AOT .NET runtime opens `/dev/urandom` at startup, before the agent can mount devtmpfs. If the node is missing, the runtime's secure RNG fails for the life of the process: `Guid.NewGuid` throws `CryptographicException`, which first showed up in the `Activity` type initializer during the first gRPC call. The base archive now holds `dev/null`, `zero`, `random` and `urandom` (mode 0666). The initramfs format version went to 2, so cached rootfs images are rebuilt. The guest CRNG itself is ready at once (RDRAND).
- **Signals are reset with a raw syscall.** The launcher resets every signal to its default with `rt_sigaction` (syscall 13) for signals 1–64, except SIGKILL and SIGSTOP, and empties the signal mask before `exec`. Without this, the launched process inherited signals the .NET runtime had set to ignored (signal 34 was seen).
- **One binary, two modes.** `/init` is the agent when run as PID 1. Run as `/init --exec ...`, it is the launcher: `setsid`, `chroot /rootfs`, user from the image's `/etc/passwd` and `/etc/group` (runc rules), `setgroups`/`setgid`/`setuid`, `chdir`, reset signals, `execvp`-style PATH search. Exit codes are 127 (not found), 126 (not executable) and 125 (setup failed). The agent never forks or waits itself; the .NET runtime reaps children, including orphans re-parented to PID 1. (Since then: the launcher is a waiting helper, `/init --helper`, which gets its task through its standard input; see "Faster small calls".)
- **Main-process output.** The main process's stdout and stderr go into a bounded buffer of 16 chunks. When nobody reads it, new output is dropped rather than stalling the process or growing memory. `ExecAsync` captures up to 16 MiB per stream and fails clearly past that. (Since then: the host holds this buffer, 1 MiB per stream; see `src/MicroVM/ProcessStreams.cs`.)
- **No network device yet.** M2 boots without a network device. `Ports`, `AllowHostAccess` and `Shares` throw `NotSupportedException` until M3/M4.
- **Agent size.** The gRPC agent (Kestrel, Grpc.AspNetCore.Server) is 11.6 MB as a static AOT binary, up from 1.1 MB for the M1 shell init. Publishing it gives no trim or AOT warnings. (Superseded on 2026-12-23: protocol 5 dropped gRPC and Kestrel; see "The agent protocol is hand-written frames, not gRPC".)
- **Agent errors go to the console.** The agent logs errors only, written directly to `/dev/console`, so they appear in `ConsoleTail`. Unexpected exceptions in an RPC become `Internal` errors with the message, which the host reports clearly.
- **`MICROVM_KERNEL_ARGS`.** When set, its value is appended to the kernel command line. It is for debugging only, for example `loglevel=7` to see more kernel messages. (Superseded by `LinuxVmOptions.KernelArguments`; see "No environment variables in the library".)
- **Ctrl+C and inherited "ignore" flags.** A Windows process started with `CREATE_NEW_PROCESS_GROUP` ignores Ctrl+C, and its children inherit that. Test runners start processes this way, so the Ctrl+C test uses a helper (`tests/Tools/CtrlC`, now `tests/Tools/ctrl-c.cs`) that clears the flag with `SetConsoleCtrlHandler(NULL, FALSE)` before starting the sample in its own console. A user's terminal doesn't have this problem.

## 2026-12-21: Build rules: no null-forgiving operator, central package versions

At the owner's request:

- **Nullable and warnings as errors everywhere.** These were already set in `Directory.Build.props`. The spikes had opted out of the root props; they now import it, so every project follows the same rules.
- **No null-forgiving operator.** The compiler has no warning for `x!`, so a small Roslyn analyzer in the repository (`build/Analyzers`, rule NNF001, severity error) reports every use. It skips generated code (the protobuf/gRPC output). It is referenced from `Directory.Build.props` as an analyzer only and is never shipped. It depends only on `Microsoft.CodeAnalysis.CSharp` (MIT) 4.14.0, which the .NET 10 compiler can load (since then updated; `Directory.Packages.props` has the version). The 37 existing uses (17 in product code, 19 in tests, 1 in a spike) were replaced with real handling: `?? throw` with a message, or accessors such as `FsNode.Entries` and `OpenVmmInstance.Client` that throw a clear error when the state is wrong.
- **Central package management.** `Directory.Packages.props` holds every version, with transitive pinning on. The floating versions (`2.*`, `3.*`) were replaced with exact ones, so restores are repeatable. Where projects had resolved different versions, the newer was kept: Google.Protobuf 3.37.1, Grpc.Tools 2.86.0.
- `spikes/build-guest.ps1` now uses `MICROVM_CONTAINER_BUILD=1`, like the agent's publish script. Its old global `IntermediateOutputPath` would have made the analyzer project share an obj folder with the spike.

## 2026-12-21: M3 implementation notes

- **Addressing comes from `NetworkOptions.Cidr`** (default `192.168.127.0/24`, SPEC section 5). The guest is `.2`, the gateway `.1`, and DNS is the gateway (consomme's resolver). All of them are sent to OpenVMM explicitly (section 9). A CIDR with host bits set is rejected rather than quietly corrected, because `IPNetwork.TryParse` clears them. Prefixes from /8 to /29 are allowed.
- **A network device is now the default.** `Network = new()` (the default) gives a NAT with no forwarded ports; `Network = null` gives no device. In M2 a default network meant no device.
- **When ports are bound.** Read at `ea38b801`: consomme creates and binds the host sockets while it resolves the NIC resource, during `CreateVM` (`net_consomme/src/resolver.rs`); it starts listening when the guest starts the queue. A port already in use therefore fails `CreateVM`. OpenVMM's message doesn't say which port, so after a failed create the library tries to bind each forwarded port itself and reports the first that fails, as `LinuxVmException` "Host port 127.0.0.1:N/tcp is already in use, or reserved by Windows". Windows' reserved port ranges fail the same way.
- **Host port 0.** The library binds port 0 with the same socket options OpenVMM uses, reads the port, releases it and passes it on. If another process takes it first, the create is retried with a new port, up to 3 attempts in all (section 9).
- **One forward per guest port and address family.** consomme keys its listeners by (address family, guest port) and rejects a duplicate only when the queue starts, which is after `CreateVM`. The library rejects such duplicates up front, along with duplicate host ports. (Since then: IPv6 host addresses are refused, so it is one forward per guest port and protocol; see "Port forwards of IPv6 host addresses are refused".)
- **Guest side.** The agent always brings `lo` up. With a network, it brings up the first Ethernet interface (found by `/sys/class/net/*/type` = 1, since virtio-net has no stable name without udev) and adds the address and default route over rtnetlink, with no DHCP client (section 8). It writes the image's `/etc/resolv.conf`, `/etc/hosts` (localhost plus the hostname) and `/etc/hostname`, as Docker does, replacing a symlink rather than writing through it. Without a network, `/etc/hosts` maps the hostname to 127.0.1.1.
- **`StartAsync` returns before the application listens** (section 5). A client that connects at once can be reset, because consomme accepts the host connection before the guest has a listener. The nginx test retries until it gets an answer. Callers that need readiness should poll.
- **`AllowHostAccess` (finding for the owner).** It maps to `allow_host_local_access` as section 9 says, and the public docs carry the LAN caveat. But at `ea38b801` that flag only stops consomme from *dropping* guest packets addressed to loopback, unspecified or link-local destinations. The guest kernel keeps 127.0.0.0/8 on its own `lo`, so on its own the flag gives the guest no address for the host's loopback. Reaching host-loopback services also needs consomme's `CreateVirtualAddressRequest` (a runtime `ModifyResource` call that maps an address in the guest subnet to a host address). Proposal: in a later milestone, when `AllowHostAccess` is on, map one fixed guest-subnet address (for example `.254`) to the host's 127.0.0.1 and document it. This is not an M3 checkbox and needs the owner's agreement, since it adds to section 9. (Decided on 2026-12-22; see the next entry. `AllowHostAccess` was later replaced by `NetworkOptions.Access`.)

## 2026-12-22: Host loopback access, and a patched OpenVMM

The owner chose to make `AllowHostAccess` reach the host's loopback through a name in the guest's `/etc/hosts`, and to patch OpenVMM for it, keeping the patch in this repository. (Since then: `NetworkOptions.Access` replaced `AllowHostAccess` and closed the host-loopback leak described below; see "NetworkAccess decides what the guest can reach". Patch 0001 stays.)

**What was found** (Windows 11 build 26300.10251, OpenVMM `ea38b801`, run in a VM, not only read):

| Guest connects to a server on the host's `127.0.0.1` via | Before any host connection | After the host connected to a forwarded port from 127.0.0.1 |
|---|---|---|
| `192.168.127.254` | no answer | **answers**, with `AllowHostAccess` off or on |
| `192.168.127.1` (gateway) | no answer | no answer |
| `127.0.0.1` | the guest itself | the guest itself |

- `allow_host_local_access` on its own made no visible difference.
- consomme rewrites the source of a host connection from 127.0.0.1 to a virtual address in the guest subnet, allocated from the top (`.254` in a /24), so the guest can reply. The mapping is kept and works both ways, and its drop filter lets mapped addresses through even with `allow_host_local_access` off. **So `AllowHostAccess = false` does not keep the guest away from the host's loopback** once anything has connected to a forwarded port. Section 11 already leaves blocking host access out of v1; the public docs now say so, and `NetworkTests.WithoutAllowHostAccessHostLoopbackOpensAfterAForwardedConnection` records the behaviour so an OpenVMM update that changes it gets noticed.
- consomme's `CreateVirtualAddress` (a `ModifyResource` NIC update) creates such a mapping on demand, but at `ea38b801` it only reaches NICs declared in `devices_config.nic_config`. Our NIC is a PCIe `VirtioDevice` (section 6), which gets no control channel, so the call fails with "no consomme NIC".

**What was done:**

- **OpenVMM patch 0001** (`third_party/openvmm/patches/0001-pcie-virtio-net-consomme-control.patch`, about 70 lines plus a unit test). It adds an optional `nic_id` to `VirtioNet`; `build_pcie_topology` creates a consomme control channel for each consomme-backed virtio-net device with a `nic_id`, and `CreateVM` registers it where `ModifyResource` looks NICs up. Devices without a `nic_id` behave as before. It is written to be offered upstream; once upstream has an equivalent, re-pin and drop the patch.
- **We build `openvmm.exe` ourselves.** `build.ps1` checks out the pinned commit, applies `patches/*.patch` in name order, and writes to `artifacts/openvmm/<commit>-<patch set>/` with `PATCHES.txt` (since moved to a committed folder; see "Commit the patched openvmm.exe"). The patch set id is a hash of the patch files, and `build/stage-runtime.ps1` refuses a binary built from another set. `fetch.ps1` no longer downloads the CI artifact; `VERSION` drops `ci_run` and `ci_artifact`. The vendored `vmservice.proto` is the patched one. D2 (pin one version, vendor its proto) still holds; D4 cited the prebuilt binary only as a reason for starting on Windows.
- **Library.** Each NIC gets a random `nic_id`. With `AllowHostAccess` on, `StartAsync` calls `CreateVirtualAddress` for `127.0.0.1` right after resuming the VM. consomme serves control requests from its queue, which starts when the guest's virtio-net driver probes, so the call completes before the agent is up; `StartTimeout` bounds it. The returned address goes to the agent as `Network.extra_hosts`, and the agent writes `host.vm.internal` into the guest's `/etc/hosts`. Agent protocol version 2.
- **Agent fix found on the way.** `Exec` returned while its stdin reader still had a read pending on the request stream, and its output pumps could still write after the call ended. Kestrel reuses HTTP/2 streams, so a later `Exec` sometimes failed with "Reading is already in progress". The handler now cancels and awaits the reader, and stops the pumps writing, before it returns.

## 2026-12-22: M4 file shares: implementation notes and escape tests

Windows 11 Home build 26300.10251, OpenVMM `ea38b801` + patch set `pec14eb3e`, run in a VM.

**Implementation:**

- **Host.** `SharePlan` validates shares before any download: guest paths must be absolute, are normalized (`//a/./b/` → `/a/b`), and may not contain `..` or be `/`; duplicates are rejected after normalizing (case-sensitive, as Linux is). `IHostPlatform.ResolveShareRoot` checks the host path: on Windows it is made full (relative to the current directory), the `\\?\C:\` form is accepted, UNC, `\\?\UNC\`, `\\.\` and volume-GUID paths and mapped network drives are rejected, and it must be an existing folder. Each share is one PCIe `VirtioFs` device, tag `s<i>`, with `metadata` on NTFS and `ro` for read-only shares.
- **Long share roots.** OpenVMM converts the root with `RtlDosPathNameToNtPathName`, which fails with `EINVAL` past `MAX_PATH`. The library passes the root as `\\?\C:\...` (`IHostPlatform.GetShareRootForVmm`). Files below the root are opened relative to its handle and have no limit.
- **Guest.** The agent mounts after writing the network files, parents before nested shares. Mount points are resolved and created with `openat2(RESOLVE_IN_ROOT | RESOLVE_NO_MAGICLINKS)` from a handle on `/rootfs`, so image symlinks resolve inside the image (`/var/run/x` lands on `/run/x`), and the mount goes through `/proc/self/fd/N` (since then: the agent uses the mount API, `fsopen`, `fsmount` and `move_mount` onto the resolved fd). A mount point that is a file or a broken symlink in the image fails `Configure`, and so `StartAsync`, with the path named. At shutdown the agent unmounts shares in reverse order (lazily if busy), then syncs and powers off (section 8).
- **Caching.** OpenVMM's virtio-fs uses a zero entry timeout and a 1 ms attribute timeout (`virtiofs/src/lib.rs`), so host-side changes are visible in the guest at once.
- `lxutil` checks the file system itself and drops `metadata` where it isn't supported, so the library's NTFS check only decides whether to ask.

**Observed behaviour, recorded for users (the `Share` docs):**

| Case | Result |
|---|---|
| Read-only share, guest root runs `mount -o remount,rw` | The remount succeeds (`/proc/mounts` shows `rw`), but every write still fails with `EROFS`: OpenVMM's `ro` refuses it. |
| File held open by a Windows program with no sharing | Read, write, rename and delete fail at once with `EACCES`; listing works. |
| Names Windows doesn't allow (`a:b`, `x?`, `*`, `<>`, `\|`, `"`, `\`) | Round-trip in the guest. On the host each reserved character is mapped to U+F000 + its code (`:` → U+F03A), as WSL does. `CON`, `nul`, `COM1`, `aux.txt`, trailing dots and spaces are stored as given. |
| Names differing only in case | One file: writing `NAME.txt` overwrote `name.txt`. |
| Share root and paths over 260 characters | Work (with the `\\?\` root above); a host path over 600 characters was read and written. |
| Writes just before `StopAsync` | On the host once `StopAsync` returns (64 MiB checked by hash). |

**Escape tests (section 10).** Layout: `root\share` shared at `/mnt/s`, and `root\outside\secret.txt` beside it (`ShareEscapeTests`).

| Attempt | Result |
|---|---|
| Host junction in the share pointing to `outside` | The guest sees a symlink whose `readlink` fails, and following it gives `EPERM`. **Not reachable.** |
| Guest symlink with an absolute target (`/etc/hostname`, or the host path of `secret.txt`) | Resolved by the guest kernel in the guest: the guest's own file, or nothing. |
| Guest symlink with a relative target leaving the share (`../outside/secret.txt`) | Resolved in the guest: `ENOENT`. |
| `..` from the share root | The guest's own parent (`/mnt`); the kernel resolves `..` before it reaches virtio-fs. |
| Hard link from the guest's root file system into the share | `EXDEV`. |
| A Windows program opening a symlink the guest made | Fails ("The file cannot be accessed by the system"): the links are WSL-style reparse points that Windows doesn't follow, so they can't lead host programs out of the share either. |

Nothing outside the shared folder was reachable. **Not tested:** host symlinks pointing outside (creating them needs admin rights or Developer Mode on this machine); a hostile guest sending raw FUSE requests (tested on 2026-12-31, see patch 0017); races where a host folder is swapped for a junction while in use.

**Escape tests on a Linux host** (M7, 2026-12-22, KVM in WSL2 Ubuntu 26.04; `LinuxShareTests`, now `UnixShareTests`). Same layout, under `/tmp`.

| Attempt | Result |
|---|---|
| Host symlink in the share to `secret.txt` (absolute, or `../outside/secret.txt`), or to the `outside` folder | The guest resolves the link target in its own file system: `ENOENT`. **Not reachable.** |
| Host hard link in the share to `secret.txt` | Readable: it is the same file. The host user put it in the share, as with copying it there. |
| Guest symlink to the host path of `secret.txt`, or to `../outside/secret.txt` | Resolved in the guest: `ENOENT`. |
| `..` from the share root | Resolved in the guest: `ENOENT`. |
| Hard link from the guest's root file system into the share | `EXDEV`. |
| A host program opening a symlink the guest made | **Followed**, as for any Linux symlink: a guest link to the host path of `secret.txt` reads it. A guest can point links anywhere, so host programs reading a share the guest wrote should not trust its links, the same as with `docker run -v`. Document for users. |

The guest reached nothing outside the share. **Not tested:** bind mounts inside the share (need root; the tests run unprivileged).

**Non-NTFS volume** (M4's third box, run later the same day on a 16 GB exFAT VHDX mounted as `R:`). The shared suite passes there except where exFAT has nowhere to keep Linux metadata, and the suite now checks that fallback when the fixture says `KeepsLinuxMetadata = false`:

| Case | Result on exFAT |
|---|---|
| `ln -s` | Fails with `EPERM` ("Operation not permitted"); nothing is left on the host. |
| `chmod`, `chown` | Exit 0 but change nothing: every file is mode `777`, owner `0:0`. |
| Execute bit | Always set, so `chmod -x` doesn't stop a script running. |

Everything else (create, rename, delete, 1 GiB and past-5-GiB large files, 10,000 small files, Unicode names, read-only shares, mount points in the image) behaves as on NTFS. The `Share` docs now list the FAT32/exFAT limits. `NonNtfsShareTests` still skips when `MICROVM_TEST_NONNTFS_DIR` is unset.

## 2026-12-22: M5 EROFS: implementation notes

The image now reaches the guest as a read-only EROFS disk under a tmpfs overlay (D8). The initramfs path stays as a debugging fallback (`MICROVM_ROOTFS=initramfs`; since then an internal option, see "No environment variables in the library") and as the reference the M5 comparison test boots.

- **Writer.** `ErofsWriter` is about 500 lines of managed code, written from the kernel's `erofs_fs.h` (GPL-2.0-only OR Apache-2.0) and checked against what `fs/erofs` enforces at 6.18: inline data may not cross a block, an xattr header with no entries is rejected, and dirents must be sorted by name bytes. Choices: 4 KiB blocks; only extended inodes (full uid/gid, 64-bit size, nanosecond mtime); no compression, shared xattrs, long xattr prefixes or chunked files; root at nid 1 so no inode number is 0; superblock without checksum. Metadata goes last, so file content streams from the layers in one pass. File tails and symlink targets up to the 64 MiB inline budget go inline after the inode; past it they take a block of their own. The UUID comes from the image id, so the same image gives the same bytes. No managed-writer cost worth stopping for (M5's escape clause).
- **Xattrs from layers.** `System.Formats.Tar` decodes PAX values as UTF-8, which turns bytes ≥ 0x80 into U+FFFD. A file capability with `cap_setuid` (bit 7) would be corrupted, though `cap_net_raw` happens to survive. `TarXattrs` walks the PAX headers itself for raw values, only for layers that have `SCHILY.xattr.*` records. It checks that it agrees with `TarReader` on which entries have them. Dropped: `trusted.overlay.*` (overlayfs would act on it in the lower layer), and namespaces EROFS has no index for. `LIBARCHIVE.xattr.*` isn't read. (Since then: `TarHeaderScan` replaced `TarXattrs`. It walks every layer, to check the image limits too, and no longer compares its entries with `TarReader`'s.)
- **Guest.** The disk is virtio-blk, `read_only`, serial `microvm-rootfs`. OpenVMM then opens the file read-only (`openvmm_helpers/src/disk.rs`) with Rust's default sharing, so several VMs can use one cached image. The agent mounts EROFS at `/lower`, a tmpfs (without `nosuid` or `nodev`, which would apply to copied-up files) at `/rw`, and overlayfs on `/rootfs`. A merged directory shows its upper directory's attributes, so the agent copies the image root's owner (`statx`, whose layout is the same on every architecture), mode and mtime to the upper root. The kernel already had `EROFS_FS_XATTR`, `EROFS_FS_SECURITY` and `OVERLAY_FS`, so it was not rebuilt.
- **Initramfs fix found by the comparison.** On debian the initramfs boot showed `/` with mtime 0, and EROFS showed the layer's `./` entry (2026-12-17). Our base archive also had a `/rootfs` entry, and the kernel applies directory times oldest last, so its mtime 0 won. The base archive now creates `/rootfs` only when no image follows (initramfs format 3).
- **fsck.erofs.** erofs-utils 1.8.6 passes our images for alpine, debian:stable-slim and nginx:alpine, and `fsck.erofs --extract` gives the flattened tree exactly: paths, types, modes, owners, link targets and SHA-256. Its `--xattrs` doesn't restore xattrs when extracting, not even from images `mkfs.erofs` made. So the capability test compares `dump.erofs` output with a `mkfs.erofs` image of the same file after `setcap cap_net_raw+ep`: same inline layout, same xattr size (48). The kernel reading it is checked by the ping test.
- **Memory.** With a disk, the memory check counts only the agent initramfs: 128 MB minimum. A 1 GiB file is read through the page cache in a 512 MB VM (`free -m`: 465 MB total, 402 MB free after boot).

## 2026-12-22: Licences

The owner chose MIT for the repository's own code (`LICENSE`); NuGet packages declare `MIT`. Every dependency is MIT,
Apache-2.0 or BSD-3-Clause (read from the packages' nuspecs), except the committed guest kernel, which is GPL-2.0:
`kernel/prebuilt/GPL-2.0.txt` sits beside it, and `THIRD-PARTY-NOTICES.md` names its complete corresponding source
(upstream tarball and SHA-256 from `kernel/VERSION`, the `config`, and the build scripts; the kernel is unmodified).
**For M6:** the runtime package ships `vmlinux`, so it must also carry `GPL-2.0.txt`, `THIRD-PARTY-NOTICES.md` and the
kernel's `config` and `SOURCE`, and its package licence must not claim MIT for the kernel. The static agent links the
.NET runtime and musl (both MIT). Pull requests are limited to collaborators (`CONTRIBUTING.md`). (Since then: the
kernel is in GitHub releases, not in git.)

## 2026-12-22: Commit the patched openvmm.exe

The owner decided to commit the patched `openvmm.exe`, as was done for the kernel: the runtime package (M6) ships it, and CI jobs can use it without Rust or a 5-minute build. `build.ps1` now writes `third_party/openvmm/prebuilt/<commit>-<patch set>/win-x64/openvmm.exe` with `PATCHES.txt`, and `stage-runtime.ps1` and CI's `whp-probe` read it from there. After changing a patch or the pin, rebuild and commit the new folder (about 22 MB each). (Since then: `build/build.cs`, targets `OpenVmm` and `Stage`, does what `build.ps1` and `stage-runtime.ps1` did, and there are `linux-x64`, `linux-arm64` and `osx-arm64` folders too. Since 2026-12-31 the binaries are in GitHub releases, not in git.)

- **Profile.** OpenVMM's `release` profile: optimized, thin LTO, `panic = abort`, `debug = true`. With MSVC the debug info goes to a separate `openvmm.pdb` (about 310 MB), which is not committed; the exe holds no symbols.
- **Local paths.** The first build embedded about 1,200 absolute paths under the builder's user profile (panic locations in crate sources, and the PDB path). `build.ps1` now passes `--remap-path-prefix` for the source checkout (`/openvmm`), cargo home (`/cargo`) and rustup home (`/rustup`), and `/PDBALTPATH:%_PDB%` so only the PDB's file name is recorded. It refuses to copy a binary that still contains the user profile path.

## 2026-12-22: M6 packages: implementation notes

- **Two packages** (since M7, one runtime package per RID; see "MicroVM.NET depends on every runtime package"). `MicroVM.NET` bundles the internal assemblies in its `lib` folder rather than publishing them as packages: their `ProjectReference`s are `PrivateAssets="all"`, a `TargetsForTfmSpecificBuildOutput` target adds their dlls, and their NuGet dependencies are repeated in `src/MicroVM/MicroVM.csproj` so they flow to consumers. Because of `PrivateAssets`, projects in the repository that use internal types (Shell, the tests) now reference those projects directly.
- **Dependency on the runtime package.** A `ProjectReference` to `src/MicroVM.Runtime.win-x64`, which pack turns into a package dependency. With `ReferenceOutputAssembly="false"` pack drops it, so it is an ordinary reference to an empty assembly (`Private="false"`). The empty dll shows up in the repository's sample and test outputs, never in a consumer's.
- **Native files.** NuGet copies `runtimes/win-x64/native/*`, including the extensionless `vmlinux` and `init`, to `runtimes/win-x64/native/` on build and RID-agnostic publish, and flattens them into the app folder on `publish -r win-x64`; `RuntimeAssets` checks both.
- **Source offer.** `kernel/SOURCE-OFFER.txt` is a GPL-2.0 section 3(b) written offer (three years, cost of distribution), asked for through the repository's issues. The issue tracker must be reachable by the public before a package is published anywhere.
- **Version.** `0.1.0-preview.1`, from `VersionPrefix`/`VersionSuffix` in `Directory.Build.props`; `pack.ps1 -VersionSuffix` overrides it (now `build.cs --target=Pack --version-suffix=x`). Packages are built locally only.
- **Windows Sandbox.** Not available on the owner's Windows 11 Home, and turning on HypervisorPlatform inside a sandbox needs a restart, which discards it. The clean-machine check was done with a new project, an empty NuGet cache and a new standard-user profile instead (see `test-runs.md`).
- **`LOCALAPPDATA`.** `Environment.GetFolderPath(LocalApplicationData)` reads the Windows known folder, not the environment variable, so setting `LOCALAPPDATA` does not move the cache or the socket folder. The socket-path error no longer suggests it.
- **CI, M5 push.** `AGigabyteImageStartsWith512MbOfMemory` failed once on the runner with "OpenVMM CreateVM failed:" and no reason, and OpenVMM logged no failed request. This was most likely our 30 s gRPC deadline expiring while OpenVMM opened a freshly written 1 GiB image (the VM worker started 17 s after OpenVMM was listening). The message now names the gRPC status when there is no detail. If it recurs as `DeadlineExceeded`, CreateVM needs a longer deadline.

## 2026-12-22: No environment variables in the library

The owner decided that a library should not change behaviour through environment variables: they are process-wide, invisible to the calling code, and leak into every VM an app starts. The three the library read are replaced:

- **`MICROVM_RUNTIME_DIR`** becomes the public `LinuxVmOptions.RuntimeDirectory`. When set, only that folder is searched, and the error names the option. When null, the package locations are searched as before.
- **`MICROVM_KERNEL_ARGS`** becomes the public `LinuxVmOptions.KernelArguments`, one argument per item, after ours. An item that is empty or has whitespace or a control character in it is rejected with `ArgumentException`, because the kernel splits its command line on spaces.
- **`MICROVM_ROOTFS`** is gone. The initramfs boot stays an internal option (`LinuxVmOptions.Rootfs`, used by the EROFS comparison test) rather than a public one, since it is only a debugging fallback. The Shell sample exposes it as `--rootfs initramfs` (since removed; see "Terminals on exec, and RunInteractiveAsync"). (Since then: `WithInitramfsImage` in `src/MicroVM.Debug` replaced the option; see "Faster commands".)

The samples take `--runtime DIR` and `--kernel-arg ARG` (Shell and Run) in place of the variables (since then only `samples/shell.cs` takes them). Tests still read `MICROVM_REQUIRE_VM` and `MICROVM_TEST_NONNTFS_DIR`, which are test settings, not library behaviour.

## 2026-12-22: No cleanup of VM folders left by crashed processes

Each VM's sockets live in `%LOCALAPPDATA%\microvm\r\<random>`. Disposing the VM deletes the folder; a process that is killed, crashes or exits without disposing its VMs leaves it behind. The 2026-12-22 audit proposed putting the process ID in the folder name and deleting folders of processes that are no longer running. The owner decided against it: every app that uses the library shares that folder, and one process should not delete what another process created, even after it has died. The leftover folders hold only a few small socket files.

## 2026-12-22: openvmm watches its own stdin (patch 0002)

SPEC section 6 asked for a supervisor on Linux that kills `openvmm` when its stdin reaches end of file. The first Linux host platform did that with a `/bin/sh` script between the library and `openvmm` (two extra processes; `trap ''` for SIGINT and SIGQUIT). It passed the SIGKILL containment test and a terminal-style Ctrl+C on KVM. The owner preferred having `openvmm` do it itself, on every host.

**What was done:**

- **OpenVMM patch 0002** (`third_party/openvmm/patches/0002-rpc-quit-on-stdin-eof.patch`): `--quit-on-stdin-eof`, used with `--rpc`. A thread reads stdin; at end of file the RPC worker is stopped, which sends the VM controller `Quit`, the same teardown as a worker stop. If teardown takes over 10 seconds, `openvmm` exits anyway. On Unix the flag also calls `setpgid(0, 0)`, so Ctrl+C in a terminal (sent to the whole foreground process group) reaches only the app; `openvmm`'s child processes inherit the group. A SIGINT handler would not do: handlers are reset across exec, so `openvmm`'s child processes would still die. `openvmm_entry` forbids unsafe code, so it uses `nix::unistd::setpgid`, which is safe, rather than `signal(SIGINT, SIG_IGN)`. Without the flag nothing changes. Written to be offered upstream.
- **Library.** `OpenVmmInstance` passes the flag on every host, and both `StartContained`s start `openvmm` directly.
- **No more job object on Windows.** The owner decided to remove the `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` job (about 90 lines of P/Invoke) so that both hosts rely on one mechanism. What it covered beyond the patch: an `openvmm` that hangs before its stdin thread starts, or one so stuck that its own exit after 10 seconds fails. Linux has those gaps too, with no backstop. A child process of the app can't hold the pipe's write end open: .NET creates the parent's end non-inheritable, and starts processes under a lock so another start can't inherit it in between. `CreateNoWindow` stays: it keeps Ctrl+C away from `openvmm` on Windows.
- **Bootstrap order.** `build\LinuxBuild` uses the library, so after a patch change the Windows `openvmm.exe` must be rebuilt and staged before `build.ps1 -Target linux-x64` can run. (Now `build.cs --target=OpenVmm --rid=linux-x64`, in any order; see "Linux builds use the released package, and no Docker".)

## 2026-12-22: MicroVM.NET depends on every runtime package (M7)

The owner chose this over one package with both RIDs and over users adding the runtime package for their host.
`dotnet add package MicroVM.NET` is enough on any host, and an app built on one host runs on the other; a
`publish -r <rid>` copies only its own runtime. The cost: every consumer downloads both runtime packages, about 30 MB
each. The two runtime projects share `build/RuntimePackage.targets`.
(Since then: linux-arm64 and osx-arm64 added a third and a fourth runtime package, set up the same way.)

**Execute permission.** NuGet on Linux extracted openvmm with the owner's execute bit, but files can arrive without it
(copied, zipped, other tools). `LinuxHostPlatform.StartContained` adds it when the owner lacks it, rather than a new
`IHostPlatform` member, since it is the only place that starts a program. A failure to start openvmm, on any host, now
reaches the caller as `VmFailedException` ("openvmm could not be started: …") instead of a raw `Win32Exception`.
(Since then: `UnixHost.StartContained` does this, for Linux and macOS.)

## 2026-12-23: NetworkAccess decides what the guest can reach (patch 0003)

Until now the guest could reach the internet and the LAN, and `AllowHostAccess` only added the host's loopback (and
didn't fully keep it closed when off; see "Host loopback access, and a patched OpenVMM"). The owner wanted a VM with
internet access but no LAN access, enforced on the host. `NetworkOptions.Access` replaces `AllowHostAccess`:

| Value | Reaches | `host.vm.internal` |
|---|---|---|
| `None` | nothing; forwarded ports still work (DNS too, until the reviews entry below) | no |
| `Local` | this host and the LAN, not the internet | yes |
| `Public` (default) | public IPv4 addresses that aren't the host's own | no |
| `Full` | everything, IPv6 included (what `AllowHostAccess = true` gave) | yes |

(Since then: `169.254.0.0/16` needs a rule of its own with every value; see "Network rules, and link-local closed by
default".)

- **Default.** `Public`, so a new VM no longer reaches the LAN. No value matches the old default.
- **Why in consomme.** Routes in the guest can be deleted by its root, and a host firewall rule needs admin, applies
  to every VM and is Windows-only. A check in OpenVMM's user-mode NAT holds against anything in the guest.
- **Patch 0003** adds an egress policy to consomme (`All`, `Internet`, `Local`, `None`) for what the guest starts: a
  TCP SYN with no connection, each UDP send, each ICMP echo. Replies on forwarded ports are always allowed. consomme's
  own drop check runs before connection lookup, so it can't be used for this. Refused TCP gets a reset, so `connect`
  fails at once; refused UDP and ICMP are dropped.
- **LAN** means private (RFC 1918), shared (100.64/10), loopback, link-local, multicast, broadcast, benchmarking and
  the other special ranges, plus the host's own addresses, found by binding a socket to the destination (cached
  10 s; follows DHCP changes and catches a host with a public IP). (Since then: the host's interface list replaced the
  socket; see "Changes after the correctness, security and performance reviews".)
- **IPv6** is refused by everything but `Full`, and the guest gets no routable IPv6 address: LAN devices often have
  global IPv6 addresses that no range check can tell from the internet.
- **Host loopback.** Virtual host addresses need `allow_host_local_access`, which only `Local` and `Full` set, so the
  leak through the reply address is closed for `Public` and `None`.
  `NetworkTests.WithoutAllowHostAccessHostLoopbackOpensAfterAForwardedConnection` is removed.
- **v1 is still for trusted code.** This does one item of section 11's "before supporting untrusted code" early.
- **Tests.** consomme unit tests for the ranges, policies, host addresses and UDP peers. VM tests, one per value:
  `FullReachesHostLoopbackByName`, `PublicReachesTheInternetButNotTheLanOrTheHost`,
  `LocalReachesTheHostAndLanButNotTheInternet` and `NoneReachesNothingButForwardedPortsWork`.

## 2026-12-23: NestedVirtualization: /dev/kvm in the guest (x64)

The owner asked for guests that can run their own VMs. `LinuxVmOptions.NestedVirtualization` and
`HostCapabilities.NestedVirtualization` join section 5, and KVM goes back into the x64 guest kernel (section 8).

- **OpenVMM needs no patch:** `VMConfig.nested_virt` is in the pinned API, and fails `CreateVm` where the host can't.
- **Never a silent fallback.** Where the host can't, `StartAsync` throws `HostNotSupportedException` before any
  download, with the fix: Windows reads WHP's `NestedVirtSupport` bit, Linux the `nested` parameter of `kvm_intel`
  or `kvm_amd`; arm64 always says no (OpenVMM refuses it, and the Pi 5's CPU has no FEAT_NV). If the guest still has
  no `/dev/kvm`, the agent fails `Configure` (protocol 3).
- **`/dev/kvm` is mode 0666,** for images that run as a non-root user. Inner VMs are no less isolated from the host
  than the guest, so the v1 trust model doesn't change.
- **One kernel for every VM** (build 4): KVM with its default sub-options (Firecracker and QEMU need the in-kernel
  I/O APIC), plus TAP, vhost, bridge, veth and nftables NAT for inner VMs' networking. 2.7 MB more file, 3.7 MB more
  memory, and no difference in boot time. A second kernel would be another committed binary and runtime file.
- **With the option off,** the host passes `initcall_blacklist=svm_init,vt_init`, so the guest's KVM doesn't print
  "not supported" into every console tail. `kernel/build.sh` fails if those names disappear, and a VM test checks
  the kernel log.
- **Left out:** enlightened VMCS (faster nested entries on Intel), because it needs `CONFIG_HYPERV`, which brings
  back the VMBus drivers. (Not since 6.18: see "Faster start".)
- **Tested on AMD only** (Windows, and WSL three levels deep). Run the nested tests on an Intel host when one is at
  hand.

## 2026-12-23: Terminals on exec, and RunInteractiveAsync

The owner wanted a public console API with good developer experience. They chose a terminal on any process, like
`docker exec -it`, over exposing the serial console: it works in a normal VM (network, shares, exec), any number at
once, with resizing. Section 5 gains `ExecOptions.Terminal`, `TerminalSize`, `VmProcess.ResizeTerminalAsync` and
`LinuxVm.RunInteractiveAsync`.

- **Agent (protocol 4).** It opens a pseudo-terminal in the image's devpts and keeps a slave fd until the process
  exits (the master reports a hangup while no slave is open). The launcher opens the slave by path after `setsid`
  and before `chroot`, and makes it the controlling terminal and fds 0 to 2. Still no fork in the agent.
- **One output stream.** A terminal merges stdout and stderr, so its output comes on `StandardOutput`. Closing
  standard input sends Ctrl+D. TERM defaults to `xterm-256color`.
- **`RunInteractiveAsync`** puts the console in raw mode behind `IHostPlatform`: VT input and output on Windows
  (input through `ReadConsoleInputW`, so a read can stop without swallowing the next key), `cfmakeraw` on Linux.
  It follows window resizes by polling, and pipes the streams with no terminal when the console is redirected.
  Standard input is read with a timeout (`poll` on Linux, `PeekNamedPipe` or a waiting Enter key on Windows): a
  blocking read can't be cancelled, and one left behind took the app's next input (found when it hung xUnit).
- **The shell-mode boot** (`microvm.shell`, the agent replaced by a shell) stays internal, for debugging a guest
  whose agent doesn't start; only the boot tests use it. The Shell sample now uses `RunInteractiveAsync` and the
  public API only, so it gets the network, and its internal `--rootfs initramfs` option is gone.
- **The C# namespace of the protocol** is `MicroVM.Agent` (was `MicroVM.Agent.V1`); the proto package, the name on
  the wire, is unchanged. (Since protocol 5 there is no proto; see the next entry.)

## 2026-12-23: The agent protocol is hand-written frames, not gRPC (protocol 5)

Kestrel, HTTP/2 and gRPC made up most of the agent: a probe with the same `Process` and socket code but no ASP.NET
built to 4 MB against the agent's 11.7 MB, and the agent sits in every VM's memory. Section 8 already named the
fallback. The owner chose to go further and drop protobuf and code generation too.

- **Framing.** Each frame is a little-endian `u32` length, a `u8` type and the payload. Fields are fixed-size
  little-endian integers, and strings and byte arrays carry a `u32` length. Frames are at most 1 MiB, output chunks
  64 KiB (since then 60 KiB; see "Faster commands"). A frame with bytes left over or missing is an error, so a mismatch
  fails at once.
- **One vsock connection per call.** Its first frame says what it is: Configure, Exec or Shutdown. An Exec
  connection then carries that process's input one way and its output the other. Closing it before `Exited` kills
  the process group, as cancelling the gRPC stream did. A failed call gets an `Error` frame with a message.
  (Since then: there are more kinds of call, and the host keeps connections for later calls; see "Faster small calls".)
- **Flow control** is the socket's: a side that stops reading stops the other side's writes, so neither buffers
  without limit.
- The host keeps gRPC for OpenVMM's management API (D1); only the agent channel changes.
- Result: 3.3 MB on x64 (was 11.7 MB). The csharpc compiler (0.2.0-alpha, static glibc, .NET 11) built the same code
  to 3.65 MB, so the owner kept Microsoft's Native AOT.

## 2026-12-23: Changes after the correctness, security and performance reviews

Three reviews of the code gave 48 findings. The decisions that came out of them:

- **`NetworkAccess.None` has no DNS** (owner's choice). A lookup through the host is a way to send data out. The other
  values keep it.
- **`LinuxVmOptions.Pull`** (owner's choice): `IfMissing`, the default, uses the cached image without asking the
  registry, as `docker run` does, so repeated starts don't meet its rate limits. `Always` looks the tag up each time.
- **The agent accepts only the host** (vsock CID 2). Any guest user could connect over vsock loopback and run commands
  as root. Kernel build 5 also turns loopback off.
- **Agent protocol 6: a window for stdin.** The agent stopped reading a connection while a process didn't read its
  input, so signals and cancellation got stuck behind it. Now at most 16 frames may be unacknowledged, and the agent
  always reads. The host closes the connection after `Exited`, so late output isn't lost.
- **Commands and environments go to the launcher in a private file,** because every guest user can read a command
  line. (Since then: through its standard input; see "Faster small calls".)
- **No cache of uncompressed layers.** They were a third copy of each image and only used once. Existing
  `microvm/layers` folders are unused and can be deleted.
- **Patch 0003 reads the host's interfaces** instead of binding a socket to each destination: a LAN with public
  addresses is now a LAN too. Networks behind another router can't be recognised.
- **Build inputs are pinned** by digest, commit or hash, and staging checks the committed binaries against
  `SHA256SUMS`. No NuGet lock files: the agent has no packages, and the library's are ordinary dependencies.
- **Not done.** Returning guest memory to the host: the pinned OpenVMM has no balloon or free page reporting.
  `mitigations=off` by default: a user can set it, and the README says how (now `docs/guide.md`). Reusing receive buffers on the host: little
  gain, and a mistake would mix up output (since then done for long outputs; see "ConnectAsync reaches guest servers
  through the agent"). Cache eviction: no clear rule yet for when an image is no longer wanted.
  Signed packages and build provenance: for the first public release.

## 2026-12-23: Metrics

The library records eight metrics on one meter, `MicroVM` (SPEC section 5). The choices behind them:

- **No package reference.** `System.Diagnostics.DiagnosticSource` is part of .NET 10, and referencing it fails the build
  (NU1510). It would be needed only for an older target framework.
- **OpenTelemetry names** (owner's choice). Its own attributes are used where they exist (`container.image.name`,
  `error.type`, `process.exit.code`, `server.address`); ours start with `microvm.`.
- **The up/down counters are observed,** not added to, so a listener that attaches late still sees the VMs that were
  already running.
- **Not included.** CPU and memory a VM really uses: the pinned OpenVMM leaves those fields of its API empty.
  Figures from inside the guest: they need a new agent message. Registry requests: .NET's `System.Net.Http` meter has
  them.

## 2026-12-23: No power throttling for openvmm

Windows may run a background process without a window at a lower clock speed (EcoQoS), and `openvmm` is one. The library
now turns that off for it with `SetProcessInformation`. OpenVMM doesn't do it itself.

Measured in one VM (Windows build 26300, Ryzen 9 5900HS, on mains power, median of 8 rounds each):

| Throttling | `awk` loop | `sha256sum` of 250 MB |
|---|---|---|
| Windows decides (before) | 6.12 s | 1.08 s |
| Off (now) | 6.00 s | 0.95 s |
| Forced on | 8.40 s | 1.49 s |

- **Cost.** A busy VM may use more battery. Not measured, and neither is the speed on battery.
- **Best effort.** A failed call is ignored: the VM works either way.

## 2026-12-24: Faster start (kernel build 6, OpenVMM patch 0004)

VMs start in about half the time on x64, mostly because of changes to our kernel's configuration. Time from `StartAsync`
to the end of the first `ExecAsync`, alpine from the cache, medians of three alternating rounds:

| Host | 1 CPU, 512 MB | 2 CPUs, 1 GB |
|---|---|---|
| Windows build 26300, Ryzen 9 5900HS | 380 -> 165 ms | 363 -> 181 ms |
| The same PC, WSL2 with KVM (nested) | 440 -> 239 ms | 418 -> 248 ms |
| Raspberry Pi 5, KVM | 773 -> 727 ms | 788 -> 738 ms |

On Windows, the kernel and `openvmm` gave about 180 ms of that at 1 CPU and the library about 25 ms. The Pi gains less:
arm64's clock was already read inside the VM, and its kernel had ftrace and `DEBUG_WX` off. Throughput, compute, shares
and memory are the same or better on x64, and unchanged on the Pi.

- **The guest's clock.** `CONFIG_HYPERV=y` lets the x64 guest read the time from the page OpenVMM shares with it. Its
  only clock before was the ACPI timer, which `openvmm` emulates: `clock_gettime` took about 4,000 ns and now takes
  about 22 ns, for programs too. This corrects "NestedVirtualization": since 6.18, VMBus has its own option
  (`CONFIG_HYPERV_VMBUS`), so Hyper-V support no longer brings its drivers back.
- **Off in the kernel:** ftrace (70 ms to start), the `DEBUG_WX` check (40 ms) and the jitter entropy source (8 ms).
  Guests lose `/sys/kernel/tracing`, `blktrace`, tracepoints and probes for `perf`, and IPsec over IPv6 (IPv4's was
  off already). Random numbers still come from virtio-rng and the CPU.
- **Patch 0004.** A guest read of memory the loader has already filled now maps 2 MB at once, not 4 KB, so the kernel
  leaves the VM less often while booting. And consomme asks Windows for the DNS servers once per VM, not twice.
- **Waiting, with no polling.** The library polled `openvmm` and the agent, and Windows rounds a 5 ms delay up to about
  16 ms. Now each says when it is ready. `openvmm` closes its standard output once its management socket is open; that
  is its own signal for a parent process. The agent connects to the host's vsock port 1025 once it listens, and
  `Configure` goes over that connection (agent protocol 7). Without a retry, `Configure` runs at most once.
- **Not text.** Looking for `openvmm`'s "listening" log line and a message on the console was as fast, but
  `OPENVMM_LOG=error` hides the first, and a kernel message or another `console=` can break up or move the second.
## 2026-12-24: Closing a command early no longer ends the VM (OpenVMM patch 0005)

Closing a command's connection while the guest was still sending could end the whole VM: `ExecAsync` output over its
limit, or a `VmProcess` disposed before its output was read. It was intermittent, on Windows and Linux.

- **Cause.** `virtio_vsock` failed to write the guest's data to the closed host socket and queued a reset for the guest,
  but kept the connection. Sending the reset then panicked: "connection should have been removed".
- **Patch 0005** removes the connection first, there and in a second place with the same mistake (a guest shutdown that
  fails). Both have a test in OpenVMM's suite that panicked before the fix.
- **Upstream.** OpenVMM's `main` had the same code on 2026-12-24, and we haven't reported it. Drop the patch once a
  pinned commit has a fix. `ClosingCommandsWhileTheyWriteKeepsTheVmRunning` checks the behaviour, but the bug fails it
  only about every other run, so run OpenVMM's tests as well.
- **Stuck processes on Windows.** After one run that hit this crash with four VMs at a time (build 26300.10251), three
  `openvmm` processes never finished exiting. "End task" does nothing to such a process: it has already ended, but its
  last thread, a virtual CPU's, is stuck in the Windows kernel. Only a restart clears them. Patch 0015 (2026-12-28)
  avoids what is probably the same problem.

## 2026-12-24: openvmm exits cleanly when the app is killed (OpenVMM patch 0006)

When the app was killed, `openvmm` crashed instead of shutting its VM down, on Windows and Linux. The VM went away
either way, but on Windows every kill logged an application error and spent seconds on a crash report.

- **Cause.** The app's end closes `openvmm`'s stderr as well as its stdin. `openvmm` then logs that it is stopping, the
  write fails, and its logging library reports that with `eprintln!`, which panics when stderr is gone.
- **Patch 0006** drops log lines that can't be written. OpenVMM's `main` had the same code on 2026-12-24.
- **Tests.** `ExitsCleanlyWhenTheAppIsGone` closes both pipes and checks the exit code. On Windows,
  `KillingTheHostProcessKillsOpenVmm` checks it with a running VM too. Both failed every time before the patch.

## 2026-12-24: Build scripts and test tools are single-file C# apps

`build/build.cs`, a Cake app, replaces the PowerShell build scripts, and the tools in `tests/Tools` are single files too.

- **Why.** One language and one entry point, checked by the compiler, on Windows and Linux. Building needs only the .NET
  SDK, not PowerShell.
- **Still shell scripts:** `kernel/build.sh`, `kernel/toolchain.sh` and `third_party/openvmm/build-linux.sh`. They run in
  Linux build images without .NET.
- **Test tools.** The VM test project builds `vm-app.cs` and `ctrl-c.cs` itself, because single-file apps can't be
  project references.

## 2026-12-24: D7 allows the agent's one connection to the host

D7 said the guest never dials the host. Since "Faster start", the agent connects to the host's vsock port 1025 once at
boot, to say it is ready, and `Configure` goes over that connection. The owner agreed to change D7 to allow this one
connection. The host still dials the guest for everything else.

## 2026-12-24: Network rules, and link-local closed by default (OpenVMM patch 0007)

On a cloud machine, a metadata service gives the machine's credentials to any program that asks, and a guest's
connections come from that machine. `Local` and `Full` allowed it.

- **`NetworkOptions.Rules`** allows or denies addresses and ranges, by port and protocol. The first match decides, then
  `Access`. This also opens a single LAN service without opening the LAN.
- **`169.254.0.0/16` needs a rule of its own,** with every `Access` value. An `Allow` for a wider range skips it, so
  `0.0.0.0/0` doesn't hand out credentials by accident.
- **No list of cloud addresses in the code.** It would be ours to keep current, and each change would rebuild OpenVMM. The
  cost: Azure's `168.63.129.16` is a public address, so `Public` still allows it. The guide lists the rules to add.
- **Rules never open the host's loopback,** because consomme gives it an address inside the guest's subnet, which a rule
  for a LAN range could cover. `Access` alone decides about `host.vm.internal`.

## 2026-12-24: Limiting openvmm's rights is left to the app

The app and `openvmm` count as one program with the same rights. The library doesn't start `openvmm` in a restricted
process; whoever runs the app gives it few rights, as `docs/security.md` recommends (owner's decision). This holds for
untrusted code too (confirmed 2026-12-31).

- **Why.** The app's owner knows which files and folders it needs. The library would need a different mechanism on each
  OS, and could break shares and paths that the app is allowed to use.
- **The cost.** A guest that broke out could reach everything the app can, including its secrets, and the app can't have
  fewer rights than its own work needs. So an app with secrets or other important data should run its VMs from a separate
  service.

## 2026-12-24: A daily check for security fixes

The workflow `upstream` runs `build/upstream.cs` every day. It opens or updates issues and changes nothing else.

- **Few kernel CVEs are urgent.** The kernel team gives nearly every fix one. An issue is opened at once only if a newer
  release of our series fixes it, it is in code our kernel has, it is rated high or critical, and it can be attacked over
  the network. The rest are in the weekly summary, because v1 runs trusted code only.
- **The cost:** most kernel CVEs aren't rated, so a serious one can wait for the weekly summary.
- **Every OpenVMM advisory is urgent,** because OpenVMM separates the VM from its host.
- **No list of ours to maintain.** The kernel build records its own source files in `compiled-files.txt`.

## 2026-12-24: The arm64 kernel offers what the x64 one does

Kernel build 2 of 6.18.71 turns off what only the arm64 defconfig had on. The x64 kernel is unchanged.

- **Board hardware:** OpenVMM's machine has an interrupt controller, a timer, a serial port, a PCIe bus and virtio
  devices, so drivers for anything else are dead weight.
- **Software:** btrfs, squashfs, eBPF programs, IPVS, VLAN, macvlan and a few more. An image now finds the same features on
  both architectures, and fewer kernel CVEs concern us. To add one, turn it on for both.
- **VMs start much faster on arm64.** btrfs brought in a RAID library that benchmarks itself at every boot;
  `kernel/required.txt` keeps it out.

## 2026-12-25: A temporary disk for what the guest writes (changes D8)

Everything a guest writes outside a share is in its memory. `/`, `/tmp` and `/dev/shm` can each grow to half of
`MemoryMb`, so big builds run out of space. The owner agreed to add `TempDisk` (SPEC section 5).

- **An object the caller creates,** not a size in `LinuxVmOptions`. The caller chooses the drive, owns the file's
  lifetime and can create it before the VM, so formatting doesn't slow the start.
- **`/` and `/tmp` go to the disk,** `/dev/shm` stays in memory. Without a `TempDisk` nothing changes.
- **A sparse file with ext4 and no journal,** formatted by a small C# writer, because images often have no `mkfs.ext4`.
  The writer follows the documented disk format, not e2fsprogs, which is GPL. Folders on file systems without sparse
  files, such as exFAT, are refused.
- **Only concurrent use is refused.** Two running VMs would corrupt the file system. The disk can be used again after its
  VM has ended, and keeps its files. Two cases are left to the user (owner's decision) and belong in the guide:
  with another image, files changed under the first one hide the new image's; after a crash, the file system may be
  damaged, and a new disk is the way out.
- **The agent must unmount the disk at shutdown.** A sync alone kept the files in the test, but ext4 then warns about an
  unchecked file system on the next mount.
- **A killed app leaves no file.** The app holds the file open as delete-on-close, so Windows deletes it when the app and
  `openvmm` are gone. "No cleanup of VM folders left by crashed processes" still holds: no process deletes another's files.
- **The file never shrinks.** OpenVMM ignores discards for plain files (`disk_file/src/lib.rs`), so space freed in the
  guest stays in use on the host until the disk is disposed.

Tried before building it, on Windows 11 Home build 26300 (NVMe, NTFS), with a throwaway change that attached a 20 GB
sparse file, formatted by
`mkfs.ext4` in the guest:

| Check | Result |
|---|---|
| Create the sparse file | 3 ms |
| Space used after `mkfs.ext4` | 5.5 MB |
| VM start with the disk attached, median of 20 | 150 ms, against 147 ms without |
| Mount in the guest (from the kernel log) | about 1 ms |
| Overlay with its writable layer on the disk | works, including deleting a file of the lower layer |
| 1 GB sequential write, then read | 1.8 to 2.1 GB/s, then 2.5 to 2.7 GB/s (memory: 4.4 to 7.8 and 11.8 GB/s) |
| 8 GB of random data written in a 512 MB VM | works, 427 MB/s including making the data |
| 20,000 small files: create, then read and remove | 0.5 to 0.6 s, then 2.1 s (memory: 0.3 and 0.5 s) |
| Files seen by the next VM, with another image | yes, after a clean unmount and after only a sync |
| App killed while its VM runs | file gone after about 0.05 s, no `openvmm` left |
| Close and delete, with about 7 GB in use | 11 ms |

The speeds include Windows's file cache.

As built, on the same machine: creating a 20 GB disk takes 1.2 ms, and a start with one 165 ms against 157 ms without
(medians of 20). Three things the trial didn't show:

- **Linux needs no `O_TMPFILE` or cleanup.** The file is unlinked as soon as it is created, and `openvmm` opens it through
  `/proc/<pid>/fd/<n>`. Tested on x64 (WSL2) and arm64 (Raspberry Pi 5), also with a killed app.
- **The last block group's bitmap must be written** even when the group is empty, or `e2fsck` reports an error. The other
  groups stay uninitialised.
- **The agent learns about the disk from a kernel argument,** `microvm.tempdisk`, because it mounts the root before the
  host connects. The protocol version is now 8, so that an older agent can't silently ignore the disk.

Changed after two independent reviews on the same day:

- **`umount` returning 0 doesn't mean the disk is unmounted.** Overlayfs has its own hold on it until the last killed
  process is gone, so a stop with a slow process powered off a mounted file system. The agent now waits until it can open
  the device with `O_EXCL`.
- **A full host drive damages files silently.** The guest's writes succeed in its cache, and the error comes later. The file
  system now goes read-only at the first metadata error, so later writes fail. The first damaged file still goes unnoticed.
- **At most 8 TiB, not 16.** Files on NTFS and ext4 stop just short of 16 TiB.
- **On Windows nobody can delete or rename the file** while the disk exists: it is opened without `FILE_SHARE_DELETE`.
- **On Linux an app that isn't dumpable is refused** with a clear message, because `openvmm` can't open its descriptors.
- **If `openvmm` can't be stopped, the disk stays claimed,** so that no second VM can use it.

## 2026-12-25: Faster commands (OpenVMM patch 0008), and MicroVM.Debug

Medians on Windows build 26300, Ryzen 9 5900HS, alpine, measured with `tests/Tools/exec-speed.cs`:

| Check | Before | After |
|---|---|---|
| Output of a command, 2 CPUs / 1 CPU | 936 / 953 MB/s | 1,781 / 1,983 MB/s |
| Input and output at once (`cat`), 2 CPUs / 1 CPU | 489 / 392 MB/s | 721 / 538 MB/s |
| `ExecAsync(["true"])` | 2.4 ms | 1.8 ms |
| 30 MB from `type` piped into `RunInteractiveAsync` | 41.8 s | 1.5 s |

Input alone, output in short lines, echo, start times and the temporary disk are about the same.

- **Patch 0008.** The guest could have only 64 KiB on its way to the host, so a full frame always waited for a credit
  update. The window is now 256 KiB, as large as Linux allows by default. The device also reads the credit that data
  packets carry, which Linux counts as told. Neither is reported upstream yet. A connection whose output isn't read
  can hold 192 KiB more in `openvmm`.
- **In the agent:** output frames of 60 KiB, so that each fits in one packet, and pipes of 1 MiB instead of 64 KiB. The
  owner chose to keep 1 MiB, although 256 KiB was as fast with 2 CPUs: a pipe only uses memory for what waits in it.
- **The launcher starts faster** (owner's choice): the agent is built without dehydrated data and at a fixed address, and
  its launcher skips two steps of the GC's start. This gives up address randomisation in the agent, and makes it 0.2 MB
  larger. The agent runs trusted code only, and the VM is the security boundary.
- **Piped input on Windows** slept up to 16 ms each time the pipe was empty, for as little as 4 KiB. It now retries for up
  to 1 ms before it sleeps. A slow writer, such as a Git Bash pipe, still meets the sleep. (Since then: it waits 0.5 to
  10 ms, on a more precise timer; see "Faster small calls".)
- **Not Channels** for the output. Reading the pipe and sending overlapped through a Channel was 18% faster with the old
  window, and no faster than a plain loop with the new one.
- **Not `Quit` without `TeardownVM`** at stop. OpenVMM's `teardown_vm` releases the VM's devices before it waits, to avoid
  a hang; its `Quit` path doesn't.
- **`src/MicroVM.Debug`** (owner's choice) holds the two other ways to boot: `ShellVm`, and `WithInitramfsImage`, which
  replaces the internal `LinuxVmOptions.Rootfs`. The library keeps one internal hook, `LinuxVmOptions.PrepareRootfs`.
  The project isn't packed. The shell mode itself stays in the agent, because a VM has only one `/init`.

## 2026-12-25: Registry logins

This changes decision D15 (anonymous pulls only), at the owner's request: `LinuxVmOptions.RegistryCredentials` gives a user
name and a password or token for private images.

- **The credentials name their registry.** The image name alone would otherwise decide who gets the password, and it may
  come from a user. For an image in another registry they aren't used, and a refusal says so.
- **Tokens are asked for with `GET` and Basic authentication,** as the registry token specification describes. Not every
  token server offers the other way, an OAuth2 password `POST`.
- **Tokens are remembered per login,** so in one process a start without the login can't use another's access.
- **A login isn't sent over plain HTTP** to another machine, even if a registry on this machine names a token server there.
- **`docker login`'s saved logins aren't read.** They are often held by credential helpers, which are programs to run. An
  explicit way to load them could come later.
- **A token server's address keeps its own query string.** It was dropped before.

## 2026-12-25: The macOS spike: A6 and A7 hold (OpenVMM patches 0009 and 0010)

Run on a MacBook Air (Apple M1, 8 GB), macOS 27.3.1 (26C91), with OpenVMM at the pin built natively and signed ad hoc
with the hypervisor entitlement, and our arm64 kernel and agent unchanged. The owner agreed to continue M8 on these
results.

**A6 holds, with patch 0009.** OpenVMM's HVF backend (`vmm_core/virt_hvf`) never delivered a PCIe MSI, so a guest with
PCIe devices hung at its first disk read. Patch 0009 (a small change with unit tests, in `virt_hvf` and `virt_support_gic`, to be offered upstream) fixes
three things:

1. `HvfPartition` didn't implement `as_signal_msi`, so every MSI was dropped. It now returns a `GicV2mSignalMsi`, as
   KVM, WHP and MSHV do; HVF has no ITS, so GICv2m is its only way.
2. The software GIC distributor had 256 interrupts, but the GICv2m SPIs are 928–991. It now takes
   `processor_topology.gic_nr_irqs()`, as KVM does.
3. The distributor latches an edge-triggered SPI only when its line rises, so each vector delivered one interrupt and
   then nothing. On HVF each MSI now marks its SPI pending directly (`Distributor::pulse_spi`), whatever the line's
   level, so two MSIs on one vector before the guest takes the first still give an interrupt.

With it, `alpine` starts in 0.7 s to agent ready, and exec, DHCP, DNS, HTTPS and TCP forwards work. OpenVMM logs many
"unknown system register ICC_*" warnings (the GIC CPU interface is partly emulated); they are harmless.

**A7 holds,** though shares no longer need it (D5 changed on 2026-12-26): the guest mounted 9P with `trans=fd` on an
accepted vsock socket.

**Patch 0010: forwarded TCP ports can be used again at once on Linux** (owner's decision). consomme bound forwards
without `SO_REUSEADDR`, so a host port with a connection in TIME_WAIT couldn't be forwarded again for a while. The patch
sets the option for TCP forwards on Linux only, where it still can't bind a port that another socket listens on. The
socket listens as soon as it is bound, because Linux lets two sockets with the option share a port until one listens:
two VMs forwarding the same port would otherwise both start, and one would get no connections. On
Windows it would let a forward take such a port, and on macOS a forward to `127.0.0.1` could share a port with another
program's wildcard listener and take its loopback traffic, so those hosts keep the wait (30 s on macOS). UDP has no
TIME_WAIT and is unchanged.

## 2026-12-26: virtio-fs on every host (changes D5); OpenVMM patch 0011 ports it to macOS

**Owner's decision.** Shares use virtio-fs on Windows, Linux and macOS. OpenVMM's virtio-fs is ported to macOS by our
patch 0011, to be offered upstream, in place of the 9P server that D5 planned for macOS. With it the owner set a guiding
principle: **the library behaves the same on every host wherever it can** (`CLAUDE.md`, working rules).

A 9P server of our own over vsock, measured against virtio-fs with the same workload (alpine, 2 CPUs, 2 GB, one share,
medians of 3 rounds), was 2–15× slower on every host:

| Test | Windows virtio-fs | Windows 9P | WSL2 virtio-fs | WSL2 9P | macOS virtio-fs (0011) | macOS 9P |
|---|---|---|---|---|---|---|
| Write 1 GiB (`dd`, fsync) | 1182 MB/s | 582 MB/s | 1387 MB/s | 309 MB/s | 2381 MB/s | 226 MB/s |
| Read 1 GiB, cold cache | 3318 MB/s | 549 MB/s | 5999 MB/s | 450 MB/s | 5707 MB/s | 440 MB/s |
| Create 10,000 small files | 4.2 s | 17.6 s | 1.0 s | 15.6 s | 1.8 s | 8.2 s |
| `ls -l` of 10,000, cold | 0.81 s | 6.2 s | 0.66 s | 7.95 s | 1.03 s | 3.57 s |
| Read 10,000 small files | 2.5 s | 14.8 s | 1.35 s | 20.0 s | 2.9 s | 8.0 s |
| `rm -rf` of 10,000 | 2.9 s | 15.1 s | 1.31 s | 16.3 s | 3.3 s | 7.7 s |

Windows 10.0.26300.10251; WSL2 Ubuntu 26.04 (kernel 6.18.33) on the same machine, share on ext4; macOS 27.3.1 on an M1.

**Why OpenVMM had no virtio-fs on macOS.** `virtiofs` and `lxutil` were built only for Windows and Linux. The Unix half
of `lxutil` used Linux-only calls (`openat2`, `O_PATH`, `statx`, `renameat2`, `/proc/self/fd`, `l*xattr`, `d_off`), and it
passed the guest's Linux numbers (open flags, errno, `AT_*`, rename and xattr flags) straight to libc, which on macOS
uses other values.

**Patch 0011** (`third_party/openvmm/patches/0011-virtiofs-on-macos.patch`, about 900 lines in `lxutil` with its tests,
two `cfg` lines elsewhere):

- Guest values are translated at the edges (`unix/macos.rs`); Linux keeps its direct path.
- `openat2` with `RESOLVE_NO_SYMLINKS | RESOLVE_BENEATH` becomes `openat` with `O_NOFOLLOW_ANY`: paths hold only normal
  components, so refusing every symlink keeps them under the share root. `O_PATH` becomes `O_EVTONLY`, `statx`
  `fstatat`, and the xattr calls work on a descriptor opened with `O_SYMLINK`.
- macOS forgets `telldir` cookies on `rewinddir`, and its exFAT driver counts stream positions among the entries
  left, so deleting entries between reads (`rm -r`) skipped others. A directory is read whole at the first read after
  opening or rewinding, and offsets are positions in that list, which deletions don't move; entries added later appear
  after a rewind, as POSIX allows. A unit test that deletes while reading runs on every host.
- On FAT and exFAT, where macOS keeps extended attributes in AppleDouble `._name` files, listings hide `._name` when
  `name` exists and give names in NFC (macOS's drivers return NFD), and symlinks fail with `EPERM`, as on Linux and
  Windows. exFAT unlinks and renames a non-ASCII name only by the form it was created with, so those retry with NFD.
- `O_EVTONLY` opens the file itself, so opens of a name alone add `O_NONBLOCK`: a FIFO in a share can't hang them.
- `mknod` of regular files, FIFOs and sockets needs root on macOS; they're made with `open`, `mkfifoat` and `bind`.
  `bind` has no `*at` form, so it runs with the thread's working directory set to the parent folder
  (`pthread_fchdir_np`): a symlink can't redirect it out of the share, and only the name counts toward the 104-byte
  limit.
- Set-user-ID bits: macOS drops them on create, and clears them on write but not on truncate; create (minus the
  umask) and truncate now behave as on Linux.
- `listxattr` hides names outside the Linux namespaces: macOS adds its own (`com.apple.provenance`), which a Linux
  guest can't name, so `cp -a` and `tar --xattrs` in the guest would fail on them.

The patched crates' tests pass on macOS, Windows and Linux, and the share suite passes in VMs on all of them, on exFAT
too (`docs/test-runs.md`, 2026-12-26).

## 2026-12-26: How the three hosts differ, measured

A probe (a Python script run by `samples/script.cs`, so in `python:3-alpine` as root) made about 60 checks of a
read-write share, a read-only share and the VM itself, on Windows (10.0.26300.10251, NTFS, `metadata`), Linux (WSL2,
Ubuntu 26.04, ext4) and macOS (27.3.1, APFS, patch 0011). Everything outside the shares matched: kernel, environment,
working directory, limits, `/tmp` on tmpfs, network devices. In the shares, these differed:

| Check | Windows | Linux | macOS | Why |
|---|---|---|---|---|
| Owner of a new file | 0:0 | host user (1000:1000) | host user, group of the folder (501:0 in `/private/tmp`) | Windows stores Linux owners in `metadata`; Unix hosts show real owners (section 10). macOS gives new files the folder's group, as BSD does |
| `chown` to another uid | works | EPERM, except to the host user's own uid | same as Linux | the same: Unix hosts can't give files away |
| `mknod` of a device | worked; EPERM since patch 0018 | EPERM | EPERM | stored as `metadata` on Windows; needs root on Unix. Patch 0018 made them alike, except for device 0:0 |
| `trusted.*`, `security.*` xattrs | work | EPERM | work | Linux needs root for those namespaces; macOS and NTFS store any name |
| Root's write keeps set-user-ID | yes | no | no | Windows emulates Linux's rule (root keeps it); on Unix the host kernel clears it, because openvmm isn't root |
| `a` and `A` | one file | two files | one file | NTFS and APFS are case-insensitive by default |
| `café` in NFC and NFD | two names | two names | one name | APFS ignores Unicode normalization |
| A name that isn't UTF-8 | EINVAL | works | EILSEQ | NTFS and APFS store Unicode names |
| `utime` precision | 100 ns | 1 ns | 1 ns | NTFS |
| A time before 1970 | reads as 1970 | kept | kept | OpenVMM's Windows backend has unsigned times |
| `readdir` order | sorted | hash order | hash order | NTFS keeps directories sorted |

These come from the host's file system, or from the owner model of section 10, and are documented there. Patch 0011
already makes macOS match Linux where macOS alone differed: it hides macOS's own xattrs (`com.apple.provenance`) and
clears set-user-ID on truncate. Also left as is, as too rare to cost a check on every write: a write on macOS clears
set-group-ID when the group can't execute the file, where Linux keeps it.

Two more could be made alike, and are left as they are for now: Windows could clear set-user-ID on root's writes, as
the Unix hosts must (another patch, against Linux's own rule), and macOS could give new files the creator's group, as
Linux does.

## 2026-12-27: Changes after the performance and hardening reviews of the agent

Two reviews of `src/MicroVM.Agent`. The hardening fixes have tests (`AgentRobustnessTests`) that failed on the old
agent, except where noted.

- **The agent creates its pool threads at boot and keeps them.** .NET creates them when work arrives, and doesn't
  handle a failure to do so. With the guest out of threads (a leak, a fork loop), PID 1 crashed within a second, with a
  kernel panic, even without a call from the host. Now such an exec fails with exit code 125 and the VM keeps running.
  The pool has as many threads as the VM has CPUs, and at least 4.
- **`/etc` is resolved inside the image,** as mount points of shares already were. An image whose `/etc` is an absolute
  symlink didn't start, and a symlink named `/etc/hosts.microvm-tmp` made the agent write outside the image.
- **`fs.protected_symlinks` and `fs.protected_hardlinks` are on,** as systemd sets them and so most Docker hosts have
  them. The kernel's default is off.
- **Closing a call while children hold its output** no longer writes an agent error to the console.
- **Without a test of their own:** the agent waits for a busy host at boot (the kernel gives up after 2 s;
  `StartTimeout` decides now); a command being started during a shutdown is killed too, so it can't hold the temporary
  disk; a shutdown no longer depends on its reply being delivered; a launch file that can't be written whole is deleted
  (since then there are no launch files; see "Faster small calls").
- **Faster commands:** the launcher changes user with system calls for its own thread. musl's functions interrupt every
  thread of the process and wait for it. `ExecAsync(["true"])` on Windows build 26300, Ryzen 9 5900HS, alpine:

  | CPUs | Before | After |
  |---|---|---|
  | 1 | 1.62 ms | 1.35 ms |
  | 2 | 1.80 ms | 1.58 ms |
  | 8 | 1.98 ms | 1.67 ms |

  Start time (152 and 154 ms, ranges overlap) and throughput are the same.
- **Tried, no gain:** no spinning in the thread pool (echo slower), no concurrent GC, uninitialised frame buffers, a
  smaller GC heap for the launcher. Running socket completions inline was mixed.
- **Not done: a launcher that runs before the .NET runtime starts.** A prototype took `ExecAsync(["true"])` from 1.8 to
  1.0 ms by wrapping `main` at link time. .NET doesn't support managed code before the runtime starts, so an SDK update
  could break it; the same in C would break D6 (one language). It needs the owner's choice.

## 2026-12-27: The agent stays on .NET 10: .NET 11's thread pool makes it slower

We built the agent for .NET 11.0.1 (SDK 11.0.101) to see whether it or runtime async makes commands faster. It is
slower on a VM with few CPUs, so D10 stands for the agent too. Both versions are supported until 14 November 2028, so
waiting costs nothing.

Medians of 7 runs of `tests/Tools/exec-speed.cs` on Windows build 26300, Ryzen 9 5900HS, alpine, 2 CPUs. The last
column is .NET 11 with the one change described below:

| | .NET 10 | .NET 11 | .NET 11, patched |
|---|---|---|---|
| `ExecAsync(["true"])` | 1.6 ms | 1.8 ms | 1.6 ms |
| Echo of 1 byte | 98 µs | 183 µs | 81 µs |
| Command output | 1,787 MB/s | 1,176 MB/s | 1,876 MB/s |
| Command input | 866 MB/s | 648 MB/s | 883 MB/s |

Start to first command (163 ms) and peak memory (about 16 MB) are the same. With 8 CPUs the two versions are within a
few percent on most tests.

**The cause** is how an idle pool worker waits for work (`LowLevelLifoSemaphore`, rewritten in .NET 11):

- .NET 10 calls `sched_yield` between checks, so other threads get the CPU. .NET 11 spins for about 35 µs without
  giving up the CPU, then sleeps. With 2 CPUs, that takes time from the command and from the rest of the agent, and
  each sleep needs a wake.
- `strace` of PID 1 over 400 commands: 117,000 `sched_yield` and 12,000 `futex` calls on .NET 10; 5 and 22,000 on
  .NET 11.
- The proof: in a test build, we changed the spin loop in `WaitSlow` to yield about 70 times, as .NET 10 does, by
  editing the IL of the Native AOT package's `System.Private.CoreLib.dll`. That is the patched column. It was only a
  test, not something to ship.
- The launcher isn't involved: it takes about 830 µs on both versions.

**What doesn't help:**

- **Runtime async:** no difference beyond noise, and an agent about 1% smaller.
- **Thread pool settings:** `UnfairSemaphoreSpinLimit=0` brings back part of the throughput (output about 1,480 MB/s)
  but not the echo time. Spinning longer makes most tests slower. The wake cooldown and
  `SpuriousDispatchNoSpinThreshold` don't close the gap.
- **Turning DATAS off:** no effect. DATAS exists only in the Server GC, and the agent uses the Workstation GC. The
  Server GC is worse here: commands take about 0.3 ms longer, with no more throughput and more memory.

**When to try again:** when a .NET 11 update or .NET 12 has a fix. The regression is known upstream
([#137494](https://github.com/dotnet/runtime/issues/137494), [#135855](https://github.com/dotnet/runtime/issues/135855)),
and the open pull request [#138808](https://github.com/dotnet/runtime/pull/138808) makes the loop yield again. We
haven't tested it.

**When building for .NET 11,** add `<LinkerArg Include="-no-pie" />`. The `sdk:11.0-alpine-aot` image links with gcc,
which turns `-static` into a position-independent executable whatever `PositionIndependentExecutable` says, and every
launch then takes about twice the page faults (278 instead of 148).

**Not covered:** arm64, Linux and macOS hosts, and the test suites, which were not run on a .NET 11 agent.

## 2026-12-27: ConnectAsync reaches guest servers through the agent (protocol 9)

A forwarded port ends at the guest's own address, so a server that listens only on the guest's `127.0.0.1` can't be
reached. It fails in a confusing way: the host connects, and the connection then ends without data (seen on Windows
build 26300). Forwards also need a network device and are fixed at the start. The owner chose to add
`LinuxVm.ConnectAsync(guestPort)` to section 5. The idea comes from `unkernel`; none of its code was used.

- **The agent makes the connection,** in a new call, `Connect`, to `127.0.0.1` and, if that refuses it, to `::1`: some
  servers told to listen on `localhost` take only `::1`. D7 holds, as the host still dials the guest.
- **Frames, not raw bytes.** OpenVMM passes a half-close by the host on as a full close, so a raw relay would cut off
  the answer to a request that ends with a half-close. The frames are those of `Exec` (`Stdin` with its window,
  `Stdout`) and seven new ones. The window lets the agent notice a closed connection while the server isn't reading.
- **It returns `VmConnection`, a `Stream` with `CompleteWritesAsync`,** because `Stream` has no half-close. .NET's
  `QuicStream` has a similar method.
- **Failures after connecting are `IOException`s,** also when the VM dies, unlike other calls: `HttpClient` and other
  users of a `Stream` handle only those. The `VmFailedException` is the inner exception.
- **Data written before a dispose still arrives,** as with a TCP socket. The host waits until the agent has it all,
  about 0.1 ms, because OpenVMM drops a closed connection with its unread bytes if the agent sends anything. The agent
  then gives the server 10 s to read it, and discards what the server still sends, so a server that ignores the close
  can go on sending that long.
- **An early answer still arrives,** such as a 413 to an upload the server doesn't read to its end. The caller reads the
  answer first and then gets the error, and until then the rest of the upload is discarded.
- **A stop doesn't cut off a server's last bytes.** The agent powers off once the host has confirmed the output, or stops
  taking it for half a second, or after 5 s.
- **TCP only,** and no listening port on the host: use a forwarded port for programs that need one. No metrics.
- **Speed next to a forwarded port,** with nginx and `HttpClient` on Windows build 26300, `ConnectAsync` first: 32
  requests at once 21,600 and 37,000/s with 2 guest CPUs, 36,400 and 37,300/s with 4; four downloads at once 3,180 and
  2,280 MB/s; an upload 690 and 940 MB/s. Every byte passes through the agent and is framed and copied, so it also costs
  the app more CPU time. Heavy parallel load with few CPUs, and large uploads, are better off with a forwarded port.
- **Commands change too,** as they share the code: the agent reports `StdinTaken` for 8 frames at once, a read from the
  socket can bring several frames, and the host reuses the 60 KiB buffers of long outputs.
- **OpenVMM patch 0012** fixes credit that its vsock device loses. When the host socket takes only a part of the buffered
  data, that part is delivered but never counted, so a long upload can stall. Two of OpenVMM's own tests fail on macOS
  without it, because its socket buffers are only 8 KiB.

## 2026-12-28: ReadFileAsync and WriteFileAsync

Files could reach the guest only through a share, fixed at the start, or through `cat` and a shell, which small images
don't have. `LinuxVm` gets `ReadFileAsync` and `WriteFileAsync` in section 5, for content in memory and for streams.

- **A helper process does the work,** the agent's own binary once more, as for commands. The agent has few threads, and a
  slow share or a FIFO would block them all. Cancellation, streaming, back-pressure and shutdown are then those of `Exec`,
  and the protocol needs only two new first frames, `ReadFile` and `WriteFile`. The price is a process per file.
  (Since then: a helper copies one file after another; see "Faster small calls".)
- **As root, with `Owner` and `Mode` as options,** like `docker cp`, instead of as the image's user: the usual need is to
  put a configuration file where that user can't write.
- **Overwrites in place,** not with a new file and a rename. It keeps the owner, the mode and hard links, writes through
  symlinks, and works for files in `/proc/sys`. So a failed write can leave a part of the content, which the documentation
  says.
- **Missing folders are created,** as for shares, because an image without a shell has no other way to make them.
- **One file at a time.** For folders there are shares.

## 2026-12-28: A command that can't be started throws ProcessStartException (protocol 10)

A failed start used to look like a program that ran and returned 127, 126 or 125, with the reason in its standard error.
`StartAsync` even succeeded when the main command didn't exist, and left a VM with nothing in it. Section 5 gets
`ProcessStartException`, which `StartAsync` and every way to run a command throw.

- **An exception, not a property on the result:** a property is easy to forget to check, and a mistyped main command
  would still look like a successful start. `docker run` fails at once too. An exit code now always comes from the program.
- **`ExitCode` stays, on the exception,** for tools that want to end like `docker run`. The message is the launcher's
  reason, not made from the code, because one code covers several causes.
- **A pipe tells a start from a failure.** The launcher opens it close-on-exec, so `execve` closes it. Before that, the
  launcher writes the failure, or that only `execve` is left to do: without either it was killed or crashed. Guessing
  from the exit code or the output can't be certain. The agent passes the pipe as a path in
  `/proc`, because .NET gives a child no other files than the standard streams.
- **Missing interpreters are named.** Linux reports a script without its interpreter, or a glibc program on alpine, as a
  missing file, which confuses people. The launcher looks into the file and says what it needs, or that a script has
  Windows line endings.
- **`Started` means that the command runs,** so `StartProcessAsync` takes 1.8 ms instead of 0.7 ms (Windows build 26300).
  `ExecAsync` takes as long as before, and so does `StartAsync`.
- **In the metrics a failed start is an `error.type`,** not an exit code.
- **A failed main process is a proper shutdown,** not a cut-off like other failed starts, because the guest is healthy. A
  `TempDisk` has no journal and may hold files of earlier VMs.

## 2026-12-28: Many commands at once, on every host (OpenVMM patches 0013 and 0014)

Starting or ending many commands at the same time could break a VM. Each command is a vsock connection of its own.

- **Patch 0013: openvmm hung on macOS.** kqueue reports a closed socket with two events. When the vsock worker saw the
  hangup without the other one, it waited again, and that wait ended at once from the cached state. The worker shares its
  thread with kqueue, so the second event was never fetched: one CPU at 100%, and a VM that no longer answered.
  `ManyAtOnceDontBlockTheAgent` and `FiftyConcurrentExecsSucceed` could trigger it.
- **Patch 0014: openvmm kept sockets open.** A wait for a socket shares ownership of it, and after the host had closed its
  end there might be no event to end the wait. On macOS and Windows about every second connection stayed open until the VM
  stopped. A macOS VM reached its limit of 10,240 files after some 20,000 commands and refused every new one. Now the
  number stays flat: about 200 sockets on the Mac during 39,600 commands, 200 at a time.
- **1024 connections can wait for the agent, not 128.** The guest's kernel refuses what doesn't fit in that queue, so 200
  commands started together could fail, on any host. openvmm keeps at most 1024 connections open per VM, so the queue
  can't overflow now. The protocol is unchanged.
- **At most 100 connections per VM are in their handshake at a time.** On macOS, openvmm's own socket takes 128 waiting
  connections and refuses the next, where Linux makes them wait. The library holds the rest back on every host.
- **Upstream.** OpenVMM's `main` had both bugs on 2026-12-28, and we haven't reported them.

## 2026-12-28: No doorbells on Windows (OpenVMM patch 0015)

`openvmm` no longer uses the Windows hypervisor's doorbells, because they could leave an `openvmm` process that never
finishes exiting. "End task" does nothing to such a process, and only a restart of Windows clears it. With Fast Startup
on, shutting down and starting again isn't enough: it has to be "Restart".

- **What a doorbell is.** The guest writes to an address to tell a virtio device that a queue has work. With a doorbell,
  the hypervisor turns that write into an event. Without one, the virtual CPU stops and `openvmm` handles the write.
- **Cause.** After many vsock connections at once with the guest's only CPU busy, Windows sometimes can't remove the
  doorbell of the vsock send queue: `WHvUnregisterPartitionDoorbellEvent` never returns. The VM still answers commands
  until then. The guest resets its devices as it shuts down, so the hang shows up then, on the `vp-0` thread. The other
  queues' doorbells are removed in microseconds.
- **It is a bug in Windows,** below the public API. Docker Sandboxes had the same hang, and Docker reports that
  Microsoft confirmed a bookkeeping bug in the hypervisor, in builds 22621 and 26200
  (https://github.com/docker/sbx-releases/issues/350). We saw it on Windows 11 build 26300.10251. The tinyvmm project
  traced the wait in the driver `vid.sys` (https://github.com/mjsabby/tinyvmm/pull/59): removing a doorbell waits until
  the driver has handled as many signals as the hypervisor says it sent, and it can have counted one too many. They saw
  it in OpenVMM too.
- **Ordinary use can trigger it too,** not only our test: about 7% of Docker's sessions on Windows hung, and WSL has a
  report from a few short sessions on our build (https://github.com/microsoft/WSL/issues/42576).
- **Nothing helps once it has happened.** The newer `WHvDeleteNotificationPort` hangs in the same driver call, and so
  does a call from another thread. Leaving the doorbells registered until the end only moves the hang to deleting the VM
  partition (1 of 8 runs), and killing `openvmm` before it removes any doorbell moves it to Windows' own cleanup. Docker
  drained the doorbells first and moved to the newer API, which only took its hangs from about 7% to 5% of sessions.
  Since v0.48.0 it uses no doorbells.
- **Patch 0015** makes `openvmm` register no doorbells on Windows, for any device: nothing suggests that the problem is
  specific to vsock. The same load then ran 57 times without a hang; with doorbells it hung in 5 of 16 runs.
- **The path without doorbells is well used.** OpenVMM has none on macOS and arm64 Linux, so those hosts have always
  worked this way. x64 Linux keeps KVM's.
- **Cost, on Windows only.** Small requests through `ConnectAsync` take about 50 us longer, and one download through it
  is about 25% slower (1.5 GB/s). Bulk command input and output is about 10% slower (`tests/Tools/exec-speed.cs`, 5
  runs). Start time, `exec`, disk and the network card are the same within the noise.
- **Linux and macOS** don't show the problem: the same load ran 19 times on WSL2 and 20 times on a Mac, with fast
  shutdowns and nothing left behind.
- **Test.** `ManyConnectionsAtOnceAreAllAccepted` runs on every host, Windows included.
- **If VMBus is ever turned on:** OpenVMM uses ports of the same Windows API for it, so check those for the same hang.
- **Until Windows is fixed.** On 2026-12-21 a WSL developer wrote that a fix is on its way in Windows, but not released
  yet. Once the Windows builds we support have it, drop patch 0015. We haven't reported the problem to OpenVMM.

## 2026-12-28: Host commands: programs in the guest call functions of the app

`LinuxVmOptions.HostCommands` gives functions of the app names, and programs in the guest run them as commands. This is
for scripts and AI agents, which could give a result only at the end until now, or needed a network and a server in the
app to ask for something while they run. The owner agreed to the API on 2026-12-28.

- **Commands, not an HTTP server or a library in the guest.** Every language and shell can run a command, it works in any
  image, with pipes and exit codes as usual, and it needs no network, port or access token. AI agents already know how to
  use a command and its `--help`.
- **The return type says what the guest sees:** text is the output, a number the exit code, nothing means success. Most
  functions are one line then. Those that need more have the streams.
- **Descriptions are optional, and print for `--help`.** The library answers that itself, so a function with a
  description never gets `--help` as its only argument. The app can list names and descriptions, for a prompt.
- **An unexpected exception doesn't show its message in the guest,** because it can hold paths or connection strings.
  `HostCommandException` is for messages that the guest should see.
- **D7 stands: the host dials the guest.** The host keeps four connections open and idle, and a call uses one of them, so
  the guest never connects to the host. This also saves a call the time to connect.
- **The connection itself goes to the program in the guest,** as an open file, instead of the agent passing data on. The
  agent, which is PID 1 with few threads, has no part in a call, and when a program is killed, its connection closes
  without anybody watching over it.
- **The program is the agent's own binary,** as a hard link, instead of a second, smaller one. Starting it takes about
  1 ms of the 1.2 ms that a call takes.
- **Standard input is read only when the function reads it.** Otherwise a host command in a `while read` loop would take
  the rest of the loop's input, as `ssh` does.
- **At most 64 at a time in one VM,** so a runaway script can't start work on the host without limit. Every process in the
  guest can run every command: the VM is the boundary, not a user in it. The guest's user id isn't passed on, because
  root in the guest could fake it.
- **The commands are fixed when the VM starts.** With one VM per script or session, functions can use its state directly.
- **A stop doesn't wait for running functions,** only cancels them: a function may be what stops the VM.
- **Speed** (Windows build 26300, 2 CPUs): 1.2 ms per call from a shell loop, against 1.6 ms for `ExecAsync`, and about
  1,900 calls per second from four loops. Data goes at 1.1 GB/s to the guest and 1.9 GB/s from it, about as fast as for a
  command. Starting a VM takes the same time with and without them.
- **Protocol 11.** An older agent is refused, as always.
- **Not included:** typed JSON arguments, terminals, and adding commands to a running VM. All can be added later without
  a breaking change.

## 2026-12-28: the API before the first release

Decided by the owner. Nothing had been published yet, so these changes break nobody; after a release they would.

- **`Command` and `Entrypoint` work as in Docker.** `Command` used to replace the image's entrypoint as well. An image
  that prepares things there, such as a database, then failed in ways that were hard to understand. An empty `Command`
  now means "no arguments", as in Compose, so `StartMainProcess = false` is what starts no main process.
- **1 CPU and 512 MB stay the defaults.** They start fastest and take the least memory: 166 ms and 85 MB on the host,
  against 203 ms and 113 MB with 2 CPUs and 2 GB (Windows build 26300, `alpine`). A build or a large `apt install` needs
  more, or a temporary disk.
- **Clearer names.** `PortForward.HostPort` and `GuestPort`: `Ports[0].Host` read like a host name. `ExecResult` has
  `StandardOutput` and `StandardError`, as a process does. Parameters are called `cancellationToken`, as in .NET; inside
  the library it stays `ct`.
- **Exceptions that .NET code already handles.** A missing guest file is a `FileNotFoundException`, one that may not be
  read or written an `UnauthorizedAccessException`, and a failed `ConnectAsync` a `SocketException`. They were inner
  exceptions of a `LinuxVmException`, so waiting for a server to listen needed an unusual `catch`.
- **Classes are sealed, with interfaces to fake them.** An abstract class could not get new members without breaking
  whoever derives from it. `ILinuxVm`, `IVmProcess` and `IHostCommandCall` can still get new members, and the
  documentation says so: they exist for tests. `VmConnection` stays a class, because it is a `Stream`; its public
  constructor wraps any stream.
- **Removed:** `HostCapabilities.Shares`, which said the same as `CanRun`; `PciPassthrough`, which was always false; and
  `ImageRef.IsArchive`, which left no room for a third kind of image. `HostCapabilities` can't be created by apps, so
  that properties can be added.
- **The command comes first, its options after it:** `ExecAsync(["make"], options, token)`, and the same for
  `StartProcessAsync` and `RunInteractiveAsync`. `ExecOptions` had the command in it, so adding a user to a call meant
  writing it anew, and options could not be used again for another command. A call with a token but no options is an
  extension method: as an overload it would make `new() { User = "app" }` ambiguous, because C# lets `new()` stand for a
  token too. A fake of `ILinuxVm` then has only one method for each call.
- **No API compatibility check in the build** for now.
- **The first release is 1.0.0** (decided 2026-12-29), not a preview. It is still for trusted code only.

## 2026-12-29: Faster small calls: waiting helpers and kept connections (protocol 12)

Medians of 3 runs of `tests/Tools/io-speed.cs`, which is new and times every kind of call, on Windows build 26300,
Ryzen 9 5900HS, alpine:

| Call | 1 CPU | 2 CPUs |
|---|---|---|
| `ExecAsync(["true"])`, one after another | 1.39 -> 1.13 ms | 1.59 -> 1.24 ms |
| The same, 20 ms apart | 3.17 -> 1.86 ms | 2.59 -> 1.22 ms |
| The same, 8 at a time | 840 -> 915 per second | 1,405 -> 1,535 per second |
| `WriteFileAsync`, 1 KB | 1.14 -> 0.15 ms | 1.32 -> 0.18 ms |
| `ReadFileAsync`, 1 KB | 1.09 -> 0.14 ms | 1.29 -> 0.16 ms |
| `ConnectAsync` to a server and close | 782 -> 636 us | 824 -> 309 us |
| `RunInteractiveAsync` with pipes: an answer to one byte | 16.9 -> 1.4 ms | 17.1 -> 1.5 ms |
| The same, output | 693 -> 1,750 MB/s | 656 -> 1,417 MB/s |

A start of `alpine` takes about 156 ms instead of 159 (medians of 15, two rounds). Reading a 256 MB file with 1 CPU is
about 3% slower (1,656 -> 1,602 MB/s, 18 runs each), because its frames now go through a pipe with their headers. Uploads
through `ConnectAsync` are perhaps 5 to 10% faster. Echo through a connection, a forwarded port or a terminal, other
transfers and the time to stop are the same within the noise.

On a MacBook Air (Apple M1, macOS 27.3.1), a start takes 44 to 47 ms instead of 54 to 55. With 1 CPU,
`ExecAsync(["true"])` takes 0.52 ms instead of 0.62, and a 1 KB file call about 0.1 ms instead of 0.5. A piped echo took
only 0.2 ms there before, so it gains little. Two open points, both only seen there:

- Reading or writing 256 MB and transfers through `ConnectAsync` are 5 to 9% slower with 1 CPU, if many other calls ran
  in the VM before. Alone in a fresh VM both versions are equally fast, so it isn't the code that copies. The kept
  connections (tried with 1, not 8) and guest memory that was never used before are not the reason; what is, isn't known.
- An answer to one byte through pipes took about 330 us instead of 285 with 2 CPUs, in 12 runs each with a wide spread.
  On Linux x64 (KVM in WSL2) it is the same in both versions (32 runs each).

What was decided:

- **Two helpers always wait for work.** More than a third of a short `ExecAsync` was .NET starting in the launcher. That
  now happens before the call. The wait costs about 0.2 MB of the guest's memory for each helper, and no start time. In
  a tight loop the CPU still has to start a helper for each command, so such a loop gains less than calls with pauses.
- **A helper copies one file after another,** instead of one .NET start for each. It speaks the frames of the protocol
  itself, so the agent only passes them on, and killing it still ends a call that is stuck. It stays only after a
  success: after a failure, some of the content may still be on its way.
- **Tasks go through the helper's standard input,** not through a file with mode 0600 as before. No other user can read
  them there either, and nothing is left to delete.
- **The host keeps up to 8 connections for later calls.** Opening one through `openvmm` took about 0.2 ms. Each call ends
  with a last frame that both sides know, so the next one can follow on the same connection. A call that is cancelled,
  killed or fails in any other way closes its connection, which is how the agent learns of it. If a kept connection turns
  out to be closed, the call fails and isn't tried again on a new one: that could run a command twice.
- **`openvmm` starts while the image is prepared.** This hides up to 27 ms of its start, if the image takes that long:
  a cached one takes 8 ms, and asking a registry more. If both fail, the error is now `openvmm`'s.
- **Piped input on Windows** is still polled: a read that waits would block every child process that inherits the pipe
  while it starts. The polls now begin 0.5 ms apart and slow down to 10 ms as the pipe stays quiet, on a timer that
  Windows doesn't round up to 16 ms.
- **`RunInteractiveAsync` copies output in pieces of 60 KB,** as they arrive from the agent, and input also goes in
  60 KB frames, so that each fits in one vsock packet.

## 2026-12-30: Packing for nuget.org picks the version

- **`Pack --publish` takes one patch above the newest release on nuget.org,** or `VersionPrefix` when that is higher. So a
  patch release needs no edit, and a new minor or major version is a deliberate one, in `Directory.Build.props`.
- **nuget.org is the record, not a file in the repository.** Packages must come from a clean, pushed commit, so a build
  that raised a number in a file would need another commit for each release. The packages name the commit they're from.
- **All five packages are asked, and get the same version,** which is above the newest of any of them. An upload that
  ended halfway then can't lead to a version that some of them already have.

## 2026-12-31: Progress of a start

`StartAsync` takes a handler that hears which stage the start is in and, for the download and for making the disk, how
far it is (section 5). The owner asked for it, and chose the shape.

- **A delegate, not `IProgress<T>`.** The class most callers would pass, `Progress<T>`, hands each report to the thread
  pool in a console app, so they can arrive out of order. The library calls the delegate itself, in order. Who has an
  `IProgress<T>` passes its `Report` method. The delegate has a name of its own, so that its rules have a place in the
  documentation.
- **Percentages only for what is measured.** The manifest gives the size of each layer, and the rest of the image's work
  is counted in bytes. A boot takes a fraction of a second and gives nothing to measure, so it has none. Nor is there one
  for the whole start: it would need guessed weights, and jump whenever something is cached.
- **`StartAsync(options, token)` stays as an overload,** with a required token. Existing calls compile and existing
  binaries run.
- **A failing handler ends its start,** instead of being ignored: a mistake in it should be seen.

## 2026-12-31: Linux builds use the released package, and no Docker

`build/LinuxBuild` references `MicroVM.NET` from nuget.org instead of `src/MicroVM`. The agent, the kernel and the Linux
`openvmm` are always built in its VMs. The owner asked for it.

- **Why.** The VM that built the agent needed an agent that spoke the current protocol. A new clone has none, nor is
  there one after a protocol change, so those builds needed Docker. The package brings its own library, `openvmm`, kernel
  and agent, which always fit together.
- **The Docker builds are gone:** `--docker`, Apple's `container` on a Mac, and `kernel/Dockerfile`, whose image is now
  pinned in `build/build.cs`. Only some unit and VM tests still use Docker, to compare with it.
- **A broken `src` no longer breaks these builds,** and they no longer test it: the VM tests do that. After a change to an
  OpenVMM patch, the Linux builds don't need the new `openvmm.exe` first.
- **A machine without a hypervisor can't build the agent.** It couldn't run a VM with it either. CI's agent job needs
  none: it runs in the SDK image itself.
- **The version is pinned** in `Directory.Packages.props`, and Dependabot proposes newer ones. A host that the pinned
  release can't boot on needs a newer release first.

## 2026-12-31: Fast transfers with programs on the same Windows PC

On Windows, most uploads through a forwarded port ran at about 100 MB/s instead of 2,000, and so did a guest's downloads
from `host.vm.internal`. OpenVMM patch 0016 gives those connections a receive buffer of 4 MiB instead of Windows' 64 KiB.

- **Why.** When a local program writes more at once than fits in the receiver's buffer, Windows often reports the data only
  10 to 25 ms later. Two sockets on loopback show it without a VM, whichever way the receiver reads. It isn't delayed
  acknowledgement: turning that off changed nothing.
- **Result,** build 26300, 96 MB each, before and after: uploads with one CPU about 115 and 1,350 MB/s; with two or four,
  anything from 96 to 2,019 before, and 1,185 to 1,798 after. Downloads by the guest in writes of 256 KB: 80 to 1,485
  before, 1,047 to 1,775 after. The best uploads were a little faster without the patch.
- **4 MiB** is as much as consomme itself holds for a connection in each direction. When the guest reads slowly, Windows can
  hold up to that much more for each of these connections. 8 and 16 MiB were faster still, up to 2,500 MB/s, but would
  let it hold that much instead.
- **Only when both ends are on this computer.** A fixed size turns off Windows' own tuning, which other connections need.
- **Only on Windows.** Uploads with two CPUs showed no such slow runs on the other hosts: 2,460 to 2,708 MB/s in WSL2, 776
  to 864 on a Raspberry Pi 5, and about 3,500 on a MacBook Air.
- **Not tested:** Windows with TCP auto-tuning turned off, where the larger buffer may have no effect.

## 2026-12-31: Port forwards of IPv6 host addresses are refused

`StartAsync` throws an `ArgumentException` for a `PortForward` whose `HostAddress` is IPv6. The owner chose this over
supporting them for now.

- **Why.** Such a forward was accepted, but each connection ended without data. consomme drops all IPv6 from the guest
  when the host has no routable IPv6 address of its own, so it never learns the guest's address. Where the host has one,
  only guest servers that listen on IPv6, such as on `[::]`, could be reached.
- **If we support them later:** accept the connection on IPv6 and pass it to the guest as IPv4. That needs nothing from
  the host's or the guest's IPv6, and reaches the servers that listen on IPv4 only. It takes an OpenVMM patch; UDP is most
  of the work, as its replies need a way back to an IPv6 address.

## 2026-12-31: A read limit, a smaller environment for openvmm and a cache folder of the app's choice

Three small steps towards running untrusted code (SPEC section 11). v1 is still for trusted code only.

- **`ReadFileAsync` into memory stops at 64 MiB** instead of 2 GB. The guest decides how long a file is, and `/dev/zero` has
  no end, so a guest could use up the app's memory. Apps that read larger files that way now get a `LinuxVmException` that
  names the two ways out: `maxBytes`, or a stream.
- **`maxBytes` is an extension method.** In `ILinuxVm` it would break the fakes that apps have written, and make
  `ReadFileAsync(path, default)` ambiguous.
- **`openvmm` gets a list of allowed variables,** the same on every host, not the app's whole environment, which often
  holds secrets. `SystemRoot` is there because Windows sockets need it, and `LD_LIBRARY_PATH` because the Linux `openvmm`
  loads OpenSSL. This keeps secrets out of `openvmm`'s own memory. It doesn't stop a process with the app's rights from
  reading them elsewhere: for that, limit the app's own rights (`docs/security.md`).
- **`ImageCacheDirectory`,** with no clean-up by the library: the owner's decision. The app knows which images it still
  needs, and deleting the folder is a rule that is easy to state.
- **A folder that exists keeps its permissions,** unlike the default cache, which is closed to other users at every start.
  The app chose it, and may keep other files in it. A cache shared by several accounts isn't supported: on Linux and macOS
  the folders inside belong to the account that ran first, and others can't write to them.

## 2026-12-31: Shares withstand requests that only a hostile guest sends (OpenVMM patch 0017)

The first of the hostile-guest tests that SPEC section 11 asks for before untrusted code. A guest with root can drive the
virtio-fs device itself, so it can send requests that Linux's client never would. The tests do that against OpenVMM's
virtio-fs code directly, outside a VM: a guest kernel would need its own driver to send them.

- **Nothing outside a share was reached,** on a share that the guest or the host changes while it is used: with names such
  as `..` and `a/b`, with every operation on a folder that was swapped for a link after the guest looked it up, or with
  random requests. A read-only share refused every change. OpenVMM resolves paths below the share's root without following
  links, and with that taken out on Windows the tests failed.
- **A guest could end `openvmm` or make it use a lot of memory,** through sizes, times and directory offsets that weren't
  checked. The host only lost that VM, which a guest can end anyway, but a request could also take gigabytes of the host's
  memory. Requests and replies are now limited to the 1 MiB that virtio-fs agrees on, and the rest fail with an error.
- **The host's devices and named pipes can't be used through a share** on Linux and macOS. Linux's client uses the
  guest's own device or pipe for such a file, so nothing that worked before changes. A hostile guest could read or write
  the pipe of a host program in a shared folder, and a device if the share holds its node, or if the app runs as root
  and the guest can create it.
- **One gap is left there.** The type is checked before and after the open, but a guest that creates over such a file, or
  swaps the file in between, still gets the host's opened for a moment, without waiting. For a few devices that is enough
  to do something: it starts a watchdog. Patch 0018 (below) leaves this only for shares that already hold such files.
- **Left as it is:** each wrong request can log a line in `openvmm`. The app keeps only the last lines, so this costs CPU
  time and no memory.
- **Not covered:** the virtqueue code that all devices share, except oversized buffers, and the other devices. The random
  requests are a small fuzzer without coverage feedback.

## 2026-12-31: Guests can't create device files in shares (OpenVMM patch 0018)

`mknod` of a character or block device in a share fails with EPERM, on every host and for every account. The owner asked
for this, to close most of the gap that patch 0017 left.

- **Why.** When the app runs as root on Linux or macOS, such a file is the host's device. A hostile guest could create one
  and make `openvmm` open it for a moment. For other accounts the host already refused it.
- **On Windows too,** although the file is only metadata there and opens nothing: a guest should see the same on every
  host. This takes something away from Windows. Unpacking a root file system with device files into a share worked there
  and now fails, as it always did on Linux and macOS without root.
- **Device 0:0 stays allowed on Windows and Linux** (the owner's decision). It marks deleted files in overlayfs, Linux
  lets anyone create it, and there is no such device to open. On macOS 0:0 is the console, so it is refused.
- **What is left:** a share in which the user already has device files. `docs/security.md` says not to share one.

## 2026-12-31: Built openvmm and kernel files are in GitHub releases, not in git

The owner decided this. It replaces "The kernel is committed to the repository" (2026-12-21) and "Commit the patched
openvmm.exe" (2026-12-22).

- **Why.** The binaries were 165 MB of the 168 MB in the history of `main`, and every OpenVMM patch added 40 to 44 MB for
  good.
- **Not from our NuGet packages.** `main` is usually ahead of the last release, and the packages are made from these files.
  They also have to get from the machine that builds them to the others: no single one builds all four `openvmm` files.
- **How.** The files are assets of the releases `openvmm-<commit>-<patch set>` and `kernel-<version>-<build>`. git keeps
  their `SHA256SUMS` and the small text files beside them. `Stage` downloads a file that isn't there and refuses one with
  another hash. Target `Upload` adds the files built on this machine.
- **`gh` only for uploads.** Downloads are plain HTTPS requests, because `gh` needs a login even for a public repository.
- **`Upload` needs a pushed commit,** which the release's tag then names. So the source code that GitHub attaches to a
  kernel release has the configuration, the build scripts and the licence, as the GPL asks.
- **They are pre-releases.** GitHub otherwise labels one "Latest", which looks like a release of the library.
- **"Latest" is for the library:** release `v<version>`, with the packages. `Pack --publish` makes it as a draft, for the
  owner to publish once nuget.org has the packages. Published earlier, it would announce a version nobody can install yet.
- **Assets are never replaced or deleted.** Older commits have their hashes, and could then be staged only after a rebuild.
- **History isn't rewritten.** Clones don't get smaller, but published packages and the kernel's source offer name commits
  by id. Older commits still have the files in git.
- **Not Git LFS:** it has quotas for storage and bandwidth, and every clone would need it installed.

## 2027-01-01: Chaos tests for the calls to the agent, and no event loop in it

A spike looked at what MicroVM.NET could take from [rill](https://github.com/davidfowl/rill), an event-loop TCP library, for
the traffic between the agent and the host. It took the way rill is tested, and not its design.

- **A cut-off answer that looked whole.** When a server in the guest reset the connection while the host was uploading,
  `ConnectAsync` could show a normal end, so a cut-off answer passed for a whole one: about 1% of such connections with
  one CPU, 22 to 26% with four. Linux reports a reset once. If the agent's write got it, its read saw a normal end and
  said so before the write's error was known. The agent now asks for the state of the TCP connection at the end. If it is
  closed in both directions, the agent waits for a write that is still going on, which then can't take long, and reports
  its error.
- **A call that failed for nothing.** About 1 in 20,000 commands and file copies, with many at once, failed with "The agent
  closed the process's connection without an exit code". The host starts its next call as soon as it has the last frame
  of the one before. If that call arrived before the agent's write of the last frame had returned, the agent took the host
  for gone and closed the connection, with the new call in hand.
- **Chaos tests** (SPEC section 14) cover `ConnectAsync`, commands, files and host commands. Before they were taken, they had
  to find bugs planted for the purpose: lost uploads, connections reused too early, buffers reused while in use, leaked
  calls, processes and files, host functions that went on without their program, and lost connections that looked like a
  normal end.
- **Nothing in the library is there for the tests.** They wrap the VM's connections from outside (`UnsafeAccessor`).
- **No event loop.** A prototype for `Connect` calls was three times the code. With one CPU, the default, it was 22% faster
  for one connection and 15% slower for 32. Downloads gained 17 to 32% and commands nothing. Not worth it for the process
  that everything in the VM depends on.
