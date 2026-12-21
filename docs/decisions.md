# Decisions and results

Dated entries, newest last. Changes to a decision in `SPEC.md` section 2 must be recorded here.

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

The pin is in `third_party/openvmm/VERSION`, and the proto at that commit is vendored as `third_party/openvmm/vmservice.proto`. CI artifacts expire after about 90 days (this one around 2027-03-17), so `third_party/openvmm/build.ps1` rebuilds the same commit from source.

The commit is 0.7.0, not the `openvmm-v0.6.0` tag that `SPEC.md` section 3 was read from. The gRPC API changed a lot between them (see "API differences" below). Everything was read and tested against `ea38b801`.

### Results

Spike code: `spikes/` (`m0-cli-boot.ps1`, `M0.Spike` on the host, `M0.Guest` and `M0.GrpcGuest` in the guest, `build-guest.ps1`).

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

1. **A listening `AF_VSOCK` socket can't be accepted through `Socket`.** `new Socket(new SafeSocketHandle(fd))` wrapping a bound, listening vsock fd throws "You must call the Bind method before performing this operation" on `AcceptAsync`. .NET can't read the local address of an unknown family. Accepting with `accept4` by P/Invoke on a dedicated thread, then wrapping each *connected* fd in `Socket`, works: sends, receives and Kestrel's `SocketConnectionContextFactory` all behave. The agent's Kestrel listener must do this (see `spikes/M0.GrpcGuest/VsockTransport.cs`).
2. **A static AOT binary can't `dlopen` libc.** P/Invokes to `"libc"` fail with `DllNotFoundException: Dynamic loading not supported`. Add `<DirectPInvoke Include="libc" />` to bind them at link time.
3. **A host half-close doesn't survive the vsock relay on Windows.** After `Shutdown(Send)` on the host's Unix socket, the guest gets a full close and its next send fails with `EPIPE`. In `vm/devices/virtio/virtio_vsock/src/connections.rs`, the relay sets the guest's *receive* shutdown when it sees the host socket as closed. The agent protocol must not rely on half-close. gRPC over HTTP/2 doesn't.
4. **`Grpc.Tools` code generation fails in the Alpine SDK image**, because its bundled `protoc` is a glibc binary. Installing `gcompat` in the build container fixes it.
5. **Serial over a Unix socket works**, connecting after CreateVM and before ResumeVM, as section 6 says.
6. Console automation: the guest's tty wraps echoed input at 80 columns. Markers to wait for must not appear in the echoed command (the spike uses `echo STEP""-END`). This only matters for tests that drive a shell; the agent replaces the shell in M2.

### API differences from `SPEC.md` section 3 (read at `ea38b801`)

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

Steps 2 to 6 pass, and 7 passes too, so the gRPC agent protocol stays (no fallback needed). Pinned commit and vendored proto: done. Reproducible build: `third_party/openvmm/build.ps1` built the same commit from source on this machine in 4 min 12 s (release profile, no extra features; `--version` reports `0.7.0+gea38b8012`, without CI's `.dirty`). All five M0 spike commands (`boot`, `vsock`, `net`, `fs`, `grpc`) pass with the source-built binary too.

The owner agreed to start M1 on 2026-12-21.

## 2026-12-21: `src/MicroVM.Hosting` project

Section 4's layout has no home for the internal contracts (`IVmBackend`, `IVmInstance`, `VmSpec`, `IHostPlatform`). `MicroVM` must reference `MicroVM.OpenVmm` to create the backend, so the contracts can't live in `MicroVM` without a reference cycle. They go in a new internal project, `src/MicroVM.Hosting`, with the Windows host platform. `MicroVM.Images` likewise throws an internal exception that `MicroVM` wraps in the public `ImageException`. No section 2 decision changes.

## 2026-12-21: M1 implementation notes

- **Runtime files.** The library looks for `openvmm.exe`, `vmlinux` and `init` in `MICROVM_RUNTIME_DIR`, then `runtimes/win-x64/native` next to the app (the NuGet layout for M6), then `microvm-runtime/` next to the app. `build/stage-runtime.ps1` gathers the pinned files into `artifacts/runtime/win-x64/`, and `build/DevRuntime.targets` copies them into sample and test output.
- **Temporary shell launcher.** `ShellVm` (internal, visible to the Shell sample and VM tests) boots an image with the agent's shell mode and exposes the serial console. M2 replaces it with `LinuxVm.StartAsync`, which throws `NotImplementedException` until then.
- **Memory check.** Before booting, `MemoryMb` must be at least 2 × rootfs size + 128 MB, because the initramfs is held twice while the kernel unpacks it (D8). Otherwise it fails with a message giving the required size.
- **Agent publish is conditional.** `PublishAot` and `StaticExecutable` are set only for `linux-musl` RIDs. That way a plain `dotnet build` on Windows doesn't restore the ILCompiler package. On this machine's SDK, that package (10.0.11) is flagged by NU1903 for GHSA-p3jp-9v83-76w9; the issue is fixed in 10.0.14. The agent is published in the `sdk:10.0-alpine-aot` container, whose SDK is 10.0.405 and not affected. The owner updated the local SDK to 10.0.405 the same day; restoring the agent for `linux-musl-x64` no longer reports NU1903.
- **No `poweroff` in `debian:stable-slim`.** VM tests power off with `poweroff -f` only where the image has it; otherwise disposing tears the VM down. The M2 agent will handle shutdown itself.

## 2026-12-21: The kernel is committed to the repository

The owner decided to commit the built kernel, because the runtime NuGet package (M6) has to include it. `kernel/build.ps1` writes `kernel/prebuilt/<version>-<build>/<arch>/`, which holds `vmlinux`, `config`, `SHA256SUMS` and `SOURCE`. The version folder means a new build is a new folder, not an overwrite. Bump `build=` in `kernel/VERSION` whenever the config or the build script changes.

- `vmlinux` is stripped (`strip --strip-all`): 43,645,824 bytes, down from 50,638,304, which is under GitHub's 50 MiB warning size. The ELF symbol table isn't loaded at boot. Panics are still symbolized from the kernel's built-in kallsyms. The unstripped image goes to `artifacts/kernel/.../vmlinux.debug`, which isn't committed.
- The build identity is fixed (`KBUILD_BUILD_TIMESTAMP`, `_USER`, `_HOST`), so a rebuild doesn't change the binary just because of the build time or machine. A bit-for-bit reproducible build has not been checked.
- `.gitattributes` marks `kernel/prebuilt/**/vmlinux` as binary, because `kernel/**` is otherwise LF text.
- Each new kernel adds about 42 MB to the history permanently. If rebuilds become frequent, move `kernel/prebuilt` to Git LFS or to release assets.

First committed build: `6.18.70-2`, vmlinux sha256 `c950d3a41f8b58d286eeee580517fb1b7c14b2c2b3422cd2888fc42c30191c40`. Its only change from `-1` is the stripping and the fixed build identity; the config is identical.
