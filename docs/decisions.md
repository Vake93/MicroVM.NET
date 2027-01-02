# Decisions and results

Dated entries, newest last. Later entries replace earlier ones where they conflict. Changes to a decision in `docs/SPEC.md` section 2 must be recorded here. Current pins: OpenVMM `ef9ac005` (0.7.0) with patches 0001–0018, kernel 6.18.71-2, agent protocol 12.

## 2026-12-21: M0 results

Windows 11 Home build 26300 x64. OpenVMM `ea38b801` (0.7.0), not the `openvmm-v0.6.0` tag SPEC section 3 was first read from. Spike code lived in `spikes/` until M6; last commit `c875f6c`.

A1–A5 passed: direct boot on WHP, gRPC over a Unix socket, vsock, consomme port forwarding, and virtio-fs on NTFS. No Windows Firewall prompt appeared for a loopback forward.

Findings that still hold:

- A listening `AF_VSOCK` socket cannot be accepted through `Socket`. Accept with `accept4`, then wrap the connected fd.
- A static AOT binary cannot `dlopen` libc. Bind with `<DirectPInvoke Include="libc" />`.
- A host half-close does not survive the vsock relay on Windows. The protocol must not rely on half-close.
- Direct boot on x64 also accepts `bzImage`; we keep `vmlinux`.
- Reset and watchdog default to restart. Set every guest power action to `HALT`.
- The gRPC agent protocol was later dropped (2026-12-23). The host still uses gRPC for OpenVMM.

## 2026-12-21: `src/MicroVM.Hosting` project

Internal contracts (`IVmBackend`, `IVmInstance`, `VmSpec`, `IHostPlatform`) live in `src/MicroVM.Hosting`, with the host platforms. They cannot live in `MicroVM` without a reference cycle.

## 2026-12-21: Build rules: no null-forgiving operator, central package versions

Nullable and warnings as errors everywhere. A repository analyzer (`build/Analyzers`, NNF001) makes `x!` an error. Package versions live only in `Directory.Packages.props`, exact and transitively pinned.

## 2026-12-22: M4 file shares

Windows 11 build 26300, OpenVMM `ea38b801` plus patches. Escape tests: `root\share` at `/mnt/s`, `root\outside\secret.txt` beside it.

Windows: a host junction in the share is not reachable (`EPERM`). Guest symlinks and `..` stay in the guest. A hard link from the guest root into the share fails with `EXDEV`. Windows programs do not follow the guest's WSL-style links. Not tested then: host symlinks that need admin rights, and a folder swapped for a junction while in use. Hostile virtio-fs requests were tested on 2026-12-31 (patch 0017).

Linux (WSL2): host and guest symlinks out of the share are not reachable. A host hard link in the share is the same file. A host program **does** follow a symlink the guest made, as with `docker run -v`. Bind mounts inside the share were not tested.

exFAT: `ln -s` fails with `EPERM`. `chmod` and `chown` succeed and change nothing; files show as mode 777, owner 0:0. The execute bit is always set. Other share operations match NTFS. `NonNtfsShareTests` skips when `MICROVM_TEST_NONNTFS_DIR` is unset.

Read-only shares stay read-only after guest root remounts them. Names Windows does not allow round-trip in the guest. Names that differ only in case are one file on NTFS.

## 2026-12-22: Licences

Repository code is MIT. The guest kernel is GPL-2.0 and unmodified. Runtime packages carry the GPL text, config, `SOURCE` and a written source offer. The agent links the .NET runtime and musl (both MIT). Pull requests are limited to collaborators.

## 2026-12-22: No environment variables in the library

A library must not change behaviour through environment variables. `MICROVM_RUNTIME_DIR` became `LinuxVmOptions.RuntimeDirectory`. `MICROVM_KERNEL_ARGS` became `LinuxVmOptions.KernelArguments`. The initramfs boot is only in `src/MicroVM.Debug`. Tests may still read `MICROVM_REQUIRE_VM` and `MICROVM_TEST_NONNTFS_DIR`.

## 2026-12-22: No cleanup of VM folders left by crashed processes

A killed or crashed process leaves its `r/<id>` folder. Another process must not delete it. The leftover holds only sockets.

## 2026-12-22: openvmm watches its own stdin (patch 0002)

`--quit-on-stdin-eof`: when the app ends, `openvmm` reads EOF and exits. On Unix the flag also puts `openvmm` in its own process group, so a terminal's Ctrl+C reaches only the app. The Windows job object was removed so every host uses this one mechanism. `CreateNoWindow` stays on Windows.

## 2026-12-22: MicroVM.NET depends on every runtime package (M7)

`dotnet add package MicroVM.NET` is enough on any host. `publish -r <rid>` keeps only that host's files. On Linux and macOS, `UnixHost.StartContained` adds execute permission to `openvmm` when the owner lacks it.

## 2026-12-23: NetworkAccess decides what the guest can reach (patch 0003)

`NetworkOptions.Access` replaced `AllowHostAccess`. Default `Public`: internet, not the LAN or this machine. `None` has no DNS. `Local` and `Full` add `host.vm.internal` to the host's `127.0.0.1` (patch 0001, `CreateVirtualAddress`). The check is in consomme, so guest root cannot change it. IPv6 is only with `Full`. With `Public` or `None`, a forwarded connection no longer opens the host loopback.

## 2026-12-23: NestedVirtualization: /dev/kvm in the guest (x64)

`NestedVirtualization` needs an x64 host whose hypervisor allows it. There is no silent fallback. `/dev/kvm` is mode 0666. With the option off, the host passes `initcall_blacklist=svm_init,vt_init`. Tested on AMD only.

## 2026-12-23: Terminals on exec, and RunInteractiveAsync

A terminal on any process, like `docker exec -it`. Terminal output comes on `StandardOutput`. `RunInteractiveAsync` uses the app console in raw mode, and pipes the streams when the console is redirected. Shell-mode boot stays internal for debugging.

## 2026-12-23: The agent protocol is hand-written frames, not gRPC (protocol 5)

Kestrel and gRPC made the agent 11.7 MB. Frames are a length, a type and a payload of at most 1 MiB. The host still uses gRPC for OpenVMM. Current agent size is recorded in SPEC section 8.

## 2026-12-23: Changes after the correctness, security and performance reviews

- `NetworkAccess.None` has no DNS.
- `PullPolicy.IfMissing` is the default; `Always` looks the tag up each time.
- The agent accepts vsock only from the host (CID 2). Kernel build 5 turns vsock loopback off.
- Stdin has a window of 16 unacknowledged frames, so signals and cancellation are not stuck behind a process that does not read.
- Uncompressed layers are not cached.
- LAN detection reads the host's interfaces. A network behind another router with public addresses counts as internet.
- Build inputs are pinned. Staging checks `SHA256SUMS`.
- Not done: returning guest memory, `mitigations=off` by default, cache eviction, signed packages.

## 2026-12-23: Metrics

One meter, `MicroVM`, with OpenTelemetry names. No extra package. Up/down counters are observed. CPU and memory a VM really uses are not available from the pinned OpenVMM API.

## 2026-12-23: No power throttling for openvmm

Windows may slow a background process without a window. The library turns that off for `openvmm` with `SetProcessInformation`. Measured on Windows build 26300, mains power, median of 8: an `awk` loop 6.12 s → 6.00 s; `sha256sum` of 250 MB 1.08 s → 0.95 s. Battery cost was not measured. A failed call is ignored.

## 2026-12-24: Faster start (kernel build 6, OpenVMM patch 0004)

On Windows build 26300, alpine from the cache, 1 CPU / 512 MB: 380 → 165 ms from `StartAsync` to the first `ExecAsync`. The x64 guest reads the clock from OpenVMM's shared page (`CONFIG_HYPERV=y`; VMBus is a separate option). ftrace, `DEBUG_WX` and the jitter entropy source are off. Patch 0004 maps already-filled guest memory in 2 MB pages. `openvmm` closes stdout when its socket is open. The agent connects to host vsock port 1025 once it is ready (protocol 7). That changed D7.

## 2026-12-24: Closing a command early no longer ends the VM (OpenVMM patch 0005)

Closing a command's connection while the guest was still sending could panic `virtio_vsock` and end the VM. Patch 0005 removes the connection first. Drop it once a pinned OpenVMM commit has the fix.

## 2026-12-24: openvmm exits cleanly when the app is killed (OpenVMM patch 0006)

When the app died, `openvmm` crashed while logging to a closed stderr. Patch 0006 drops log lines that cannot be written.

## 2026-12-24: Build scripts and test tools are single-file C# apps

`build/build.cs` replaced the PowerShell build scripts. `kernel/build.sh`, `kernel/toolchain.sh` and `third_party/openvmm/build-linux.sh` stay shell scripts: they run in Linux images without .NET.

## 2026-12-24: D7 allows the agent's one connection to the host

At boot the agent connects to the host once, to say it is ready. The host still dials the guest for everything else. Host commands use connections the host opened beforehand.

## 2026-12-24: Network rules, and link-local closed by default (OpenVMM patch 0007)

`NetworkOptions.Rules`: the first match decides, then `Access`. `169.254.0.0/16` needs a rule of its own with every `Access` value. There is no list of cloud addresses in the code; the guide lists Azure, Alibaba, AWS and Google Cloud. Rules never open the host loopback.

## 2026-12-24: Limiting openvmm's rights is left to the app

The app and `openvmm` count as one program with the same rights. The library does not start `openvmm` in a restricted process. Confirmed again on 2026-12-31.

## 2026-12-24: A daily check for security fixes

The workflow `upstream` runs `build/upstream.cs` every day. A kernel CVE opens an issue at once only if a newer release of our series fixes it, it is in code our kernel has, it is rated high or critical, and it can be attacked over the network. Every OpenVMM advisory is urgent. The kernel build records its source files in `compiled-files.txt`.

## 2026-12-24: The arm64 kernel offers what the x64 one does

Kernel 6.18.71-2 turns off board hardware and software the x64 kernel does not have, except what x64 has for nested VMs. An image finds the same features on both. btrfs brought in a RAID library that slowed every arm64 boot.

## 2026-12-25: A temporary disk for what the guest writes (changes D8)

`TempDisk` is an object the caller creates. `/` and `/tmp` go to a sparse ext4 file with no journal; `/dev/shm` stays in memory. Size 64 MiB to 8 TiB. Folders without sparse files are refused. One running VM at a time. After a crash the file system may be damaged. On Windows the file is delete-on-close. On Linux and macOS it is unlinked at create. The file never shrinks. The agent unmounts the disk and waits until it can open the device with `O_EXCL`. A full host drive makes the guest file system read-only after the first damaged write. On Linux an app that is not dumpable is refused.

## 2026-12-25: Faster commands (OpenVMM patch 0008), and MicroVM.Debug

Patch 0008 raises the vsock window to 256 KiB. Output frames are 60 KiB. Agent pipes are 1 MiB. The agent is built without dehydrated data and at a fixed address. `src/MicroVM.Debug` holds `ShellVm` and `WithInitramfsImage`; it is not packed.

## 2026-12-25: Registry logins

This changed D15. `RegistryCredentials` name their registry. Tokens are asked for with GET and Basic authentication, remembered per login, and not sent over plain HTTP to another machine. `docker login` is not read.

## 2026-12-25: The macOS spike: A6 and A7 hold (OpenVMM patches 0009 and 0010)

MacBook Air (M1), macOS 27.3.1. A6: OpenVMM boots a Linux arm64 guest after patch 0009 makes HVF deliver PCIe MSIs (GICv2m). A7: 9P over vsock worked; shares no longer use it. Patch 0010 sets `SO_REUSEADDR` on Linux TCP forwards only.

## 2026-12-26: virtio-fs on every host (changes D5); OpenVMM patch 0011 ports it to macOS

Shares use virtio-fs on every host. A 9P server of our own was 2–15× slower. Patch 0011 ports OpenVMM's virtio-fs to macOS: it translates Linux flags, refuses symlink escapes, reads a directory as a snapshot, hides AppleDouble `._` files, and hides macOS xattrs. The library behaves the same on every host wherever it can.

## 2026-12-26: How the three hosts differ, measured

A probe in `python:3-alpine` checked shares on Windows (NTFS, `metadata`), Linux (WSL2, ext4) and macOS (APFS). Outside shares, the hosts matched. In shares:

| Check | Windows | Linux | macOS |
|---|---|---|---|
| Owner of a new file | 0:0 | host user | host user, folder's group |
| `chown` to another uid | works | EPERM, except own uid | same as Linux |
| `mknod` of a device | EPERM since patch 0018, except 0:0 | EPERM, except 0:0 | EPERM |
| `trusted.*`, `security.*` xattrs | work | EPERM | work |
| Root's write keeps set-user-ID | yes | no | no |
| `a` and `A` | one file | two files | one file |
| `café` NFC and NFD | two names | two names | one name |
| A name that isn't UTF-8 | EINVAL | works | EILSEQ |
| `utime` precision | 100 ns | 1 ns | 1 ns |
| A time before 1970 | reads as 1970 | kept | kept |

Left as they are: Windows could clear set-user-ID on root's writes; macOS could give new files the creator's group. A write on macOS clears set-group-ID when the group cannot execute the file.

## 2026-12-27: Changes after the performance and hardening reviews of the agent

The agent creates its pool threads at boot (at least 4). `/etc` is resolved inside the image. `fs.protected_symlinks` and `fs.protected_hardlinks` are on. The launcher changes user with syscalls for its own thread. A launcher that runs before the .NET runtime starts was not taken.

## 2026-12-27: The agent stays on .NET 10: .NET 11's thread pool makes it slower

On Windows build 26300, 2 CPUs, .NET 11 made short commands and echo slower. The cause is the idle pool worker's spin. D10 stands. Try again when a later runtime yields again. Not covered: arm64, Linux and macOS hosts.

## 2026-12-27: ConnectAsync reaches guest servers through the agent (protocol 9)

A forwarded port cannot reach a server that listens only on the guest loopback. `ConnectAsync` connects to `127.0.0.1`, then `::1`. Frames, not raw bytes, because OpenVMM turns a host half-close into a full close. Failures after connecting are `IOException`s. TCP only. Patch 0012 fixes vsock credit lost on a partial write. Heavy parallel load is better off with a forwarded port.

## 2026-12-28: ReadFileAsync and WriteFileAsync

A helper process copies the file as root. Overwrites in place, so a failed write can leave a part of the content. Missing folders are created. One file at a time.

## 2026-12-28: A command that can't be started throws ProcessStartException (protocol 10)

A missing command is an exception, not exit 127. `ExitCode` stays on the exception (127, 126, 125). A close-on-exec pipe tells a successful `execve` from a failure. Missing interpreters are named. A failed main process shuts the guest down properly, so a `TempDisk` stays clean.

## 2026-12-28: Many commands at once, on every host (OpenVMM patches 0013 and 0014)

Patch 0013: on macOS, a vsock hangup could spin one CPU and freeze the VM. Patch 0014: closed sockets stayed open until the VM stopped. The agent listen queue is 1024. At most 100 connections per VM are in handshake at a time.

## 2026-12-28: No doorbells on Windows (OpenVMM patch 0015)

Windows hypervisor doorbells could leave an `openvmm` process that never exits; only a restart of Windows clears it. Patch 0015 registers no doorbells on Windows. Cost on Windows: small `ConnectAsync` requests about 50 µs longer; one download about 25% slower. Drop the patch once supported Windows builds have the fix.

## 2026-12-28: Host commands: programs in the guest call functions of the app

`HostCommands` are commands, not an HTTP server. Text is output, a number is the exit code. `--help` prints the description. An unexpected exception does not show its message in the guest. The host keeps idle connections; the guest never dials the host. At most 64 at a time. A stop cancels running functions and does not wait. On Windows build 26300, 2 CPUs: 1.2 ms per call.

## 2026-12-28: the API before the first release

`Command` and `Entrypoint` follow Docker. Defaults stay 1 CPU and 512 MB. `HostPort`/`GuestPort`, `StandardOutput`/`StandardError`. Missing guest files are `FileNotFoundException`; refused files `UnauthorizedAccessException`; a failed `ConnectAsync` is `SocketException`. Classes are sealed; interfaces exist for fakes. The command comes first, then options. The first release is 1.0.0, still for trusted code only.

## 2026-12-29: Faster small calls: waiting helpers and kept connections (protocol 12)

Two helpers always wait. A helper copies one file after another. Tasks go on the helper's standard input. The host keeps up to 8 connections. `openvmm` starts while the image is prepared. On Windows build 26300, `ExecAsync(["true"])` with 1 CPU: 1.39 → 1.13 ms.

## 2026-12-30: Packing for nuget.org picks the version

`Pack --publish` takes one patch above the newest release on nuget.org, or `VersionPrefix` when that is higher. All five packages get the same version. Packages come from a clean, pushed commit.

## 2026-12-31: Progress of a start

`StartAsync` takes a delegate, not `IProgress<T>`, so reports stay in order. Percentages only for download and disk. A failing handler ends the start. `StartAsync(options, token)` stays.

## 2026-12-31: Linux builds use the released package, and no Docker

`build/LinuxBuild` uses `MicroVM.NET` from nuget.org, pinned in `Directory.Packages.props`. Agent, kernel and Linux `openvmm` build in those VMs. Docker remains only for some tests.

## 2026-12-31: Fast transfers with programs on the same Windows PC

OpenVMM patch 0016 gives local forwarded connections a 4 MiB receive buffer on Windows. Uploads through a forwarded port had run at about 100 MB/s instead of about 2,000. Only when both ends are on this computer. Not tested with TCP auto-tuning off.

## 2026-12-31: Port forwards of IPv6 host addresses are refused

An IPv6 `HostAddress` throws `ArgumentException`. Such a forward was accepted, then each connection ended without data.

## 2026-12-31: A read limit, a smaller environment for openvmm and a cache folder of the app's choice

`ReadFileAsync` into memory stops at 64 MiB; `maxBytes` is an extension method. `openvmm` gets a fixed environment list, the same on every host. `ImageCacheDirectory` is the app's folder; the library never deletes it. A missing folder is created closed to other users. One that exists keeps its permissions. On Windows the default cache is not given an ACL of its own: profiles are private already. On Linux and macOS the default cache is mode 0700.

## 2026-12-31: Shares withstand requests that only a hostile guest sends (OpenVMM patch 0017)

Hostile virtio-fs requests reached nothing outside a share. Requests and replies are limited to 1 MiB. Host devices and named pipes cannot be used through a share on Linux and macOS, except for a race that can open such a file for a moment. Patch 0018 leaves that only for shares that already hold device files. Other devices were not fuzzed.

## 2026-12-31: Guests can't create device files in shares (OpenVMM patch 0018)

`mknod` of a device in a share fails with EPERM on every host. Device 0:0 stays allowed on Windows and Linux (overlayfs whiteouts). On macOS 0:0 is the console, so it is refused. Do not share a folder that already holds device files.

## 2026-12-31: Built openvmm and kernel files are in GitHub releases, not in git

This replaced committing the binaries. Assets of `openvmm-<commit>-<patch set>` and `kernel-<version>-<build>`. git keeps `SHA256SUMS`. `Stage` downloads over HTTPS and checks the hash. `Upload` never replaces an asset. History was not rewritten.

## 2027-01-01: Chaos tests for the calls to the agent, and no event loop in it

Two bugs: a guest reset during an upload could look like a normal end of `ConnectAsync`; a kept connection could close under the next call. Chaos tests cover Connect, commands, files and host commands. No event loop: a prototype was larger, and mixed in speed. Nothing in the library exists only for the tests.

## 2027-01-02: A stop reads the last output ahead

A test lost output of `ConnectAsync` now and then when it read slowly during a stop. The agent powers off after 500 ms without progress, but it sees progress only when a buffer on the way has room again. An app that read 60 KB every 47 ms already lost some. A process's output had the same gap, with only 100 ms after its exit. Now the host holds 16 MiB for each connection and each output of a process during a stop, instead of 1 MiB, so the app's speed no longer matters. That is more than the guest's buffers hold, which is up to about 10 MB. The main process's output is discarded at 1 MiB, as before. Longer waits in the agent were not an option: a stop would wait as long for a connection that nobody reads.

## 2027-01-02: Names of temporary files in the cache

They begin with `microvm-`, and only those are cleaned up. A bare GUID, as in 1.0.0 and 1.1.0, could be another program's file in a folder that the app chose. So what these versions left in `tmp` when they were killed is no longer deleted. Say so in the release notes: delete `tmp` in the cache folder by hand while no VM starts.

## 2027-01-02: The docs state the security posture, not what to use the package for

The README, `docs/security.md`, `SECURITY.md`, the skill and the package description said "for trusted code only" and told readers what not to run. Now they say what is protected, what isn't and what hasn't been reviewed, and the reader decides. D16 stands: v1 is built for code the caller trusts, and isn't described as safe for other code.
