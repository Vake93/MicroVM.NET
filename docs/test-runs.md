# VM test runs

VM tests (`Category=Vm`) need a hypervisor: Windows Hypervisor Platform, KVM or Hypervisor.framework. CI's `vm` and `vm-kvm` jobs run them on hosted runners when started by hand; Linux arm64 runs are by hand on a Raspberry Pi 5, and macOS runs on an Apple silicon Mac (SPEC section 14). Local runs are recorded here. A skipped test is never counted as a pass.

## 2026-12-21: M1

- Machine: Windows 11 Home, build 26300.10251, x64 (AMD Ryzen 9 5900HS, 40 GB RAM)
- Runtime: openvmm `ea38b801` (0.7.0, CI artifact), kernel 6.18.70-1 (`kernel/VERSION`), agent shell init from `src/MicroVM.Agent`
- Command: `dotnet test tests\MicroVM.VmTests --filter "Category=Vm"`
- Result: **6 passed, 0 failed, 0 skipped**, 9.4 s in total
- Re-run after the SDK update to 10.0.405: 6 VM tests and 70 unit tests passed, 0 skipped
- Re-run with the committed, stripped kernel 6.18.70-2: 6 VM tests and 70 unit tests passed, 0 skipped

| Test | Result |
|---|---|
| `BootTests.BootsAlpineFromRegistryToShell` | passed |
| `BootTests.BootsAlpineFromDockerSaveFileToShell` | passed |
| `BootTests.BootsDebianFromRegistryToShell` | passed |
| `BootTests.PrivateDirectoryIsRemovedAfterDispose` | passed |
| `BootTests.TooLittleMemoryFailsBeforeBooting` | passed |
| `ContainmentTests.KillingTheHostProcessKillsOpenVmm` | passed |

Also run by hand: the `samples/Shell` sample booted `alpine` from the registry and from a `docker save` file (`--archive`) to a shell prompt, ran commands and powered off. No `openvmm` process was left afterwards.

The same day, the Docker comparison (`Category=Docker`, in the unit tests) passed with 0 differences for `alpine` (514 entries), `debian:stable-slim` (3,268) and `nginx:alpine` (8 layers, 2,120). Unit tests: 67 passed.

### "With HypervisorPlatform off, the error says how to turn it on"

The owner accepted the unit tests as proof (2026-12-21), with no real run with the feature turned off. `WindowsHostChecksTests` gives simulated host facts to `WindowsHostChecks.Evaluate`: feature off (no `WinHvPlatform.dll`), enabled but not restarted, virtualization off in firmware, Windows 10, and non-x64. The tests check that each message gives the fix: the `Enable-WindowsOptionalFeature ... HypervisorPlatform` command run as Administrator, plus a restart. Gathering the facts on a real machine was tested only on this machine, with the feature on.

## 2026-12-21: M2

- Machine: Windows 11 Home, build 26300.10251, x64 (AMD Ryzen 9 5900HS, 40 GB RAM)
- Runtime: openvmm `ea38b801` (0.7.0, CI artifact), kernel 6.18.70-2 (committed), gRPC agent from `src/MicroVM.Agent` (static AOT, 11.6 MB), initramfs format 2
- Command: `dotnet test tests\MicroVM.VmTests --filter "Category=Vm"`
- Result: **26 passed, 0 failed, 0 skipped**, 2.9 min in total. Unit tests (`Category!=Docker`): 89 passed, 0 skipped.

| M2 checkbox | Test | Result |
|---|---|---|
| `echo out; echo err >&2; exit 3` returns exactly that | `ExecTests.ExecReturnsExitCodeAndBothStreamsExactly` | passed |
| 100 MB through stdin and back, bounded memory | `ExecTests.HundredMegabytesThroughStdinAndBackWithBoundedMemory` | passed: 0.8 s, host managed heap +9.3 MB, agent VmHWM 36.5 MB |
| 50 concurrent execs | `ExecTests.FiftyConcurrentExecsSucceed` | passed |
| Cancellation leaves no guest process; orphans reaped | `ExecTests.CancellationKillsTheWholeProcessGroup`, `ExecTests.OrphanedProcessesAreReaped` | passed |
| Named non-root user: uid, gid, groups | `ExecTests.NamedNonRootUserGetsUidGidAndSupplementaryGroups` | passed |
| `yes \| head -1` ends normally | `ExecTests.SigpipeIsResetSoPipelinesEndNormally` | passed |
| Kernel panic gives `VmFailedException` with the panic text | `LifecycleTests.KernelPanicGivesVmFailedExceptionWithThePanicText` | passed |
| 100 start/stop cycles leak nothing | `LifecycleTests.HundredStartStopCyclesLeakNothing` | passed: 146 s (1.46 s a cycle); handles 577 → 590; temp entries +0; no run directories or `openvmm` children left |
| Ctrl+C in a console app stops the VM cleanly | `CtrlCTests.CtrlCInAConsoleAppStopsTheVmCleanly` | passed: exit code 0, "Stopped." logged, `openvmm` gone |

Also passed in the same run: the 6 M1 tests and `ExecTests` for signals, the output cap, environment and working directory, exit codes 126/127 and disposing a running process; `LifecycleTests` for the main process exiting, the image's Entrypoint and Cmd, stop with SIGTERM, stop killing a process that ignores SIGTERM, and failed starts leaving nothing behind.

Earlier runs the same day failed for reasons outside the code under test:
- The first full run hit Docker Hub's anonymous pull limit (429) in 25 of 26 tests. That led to the registry change in `decisions.md`.
- The Ctrl+C test opened the sample's process handle only after the sample had already exited cleanly, so it couldn't read the exit code. Fixed in the test.
- `BootsAlpineFromDockerSaveFileToShell` ran `docker pull` while Docker Hub was still returning 429. The test now pulls only when Docker doesn't already have the image. In one full run, `docker image inspect` still reported the image missing and the pull hit 429 again. The cause isn't known; the test now logs the inspect error. It passed alone and in the following full run.

## 2026-12-21: M3

- Machine: Windows 11 Home, build 26300.10251, x64 (AMD Ryzen 9 5900HS, 40 GB RAM)
- Runtime: openvmm `ea38b801` (0.7.0, CI artifact), kernel 6.18.70-2 (committed), agent with netlink network setup
- Command: `dotnet test tests\MicroVM.VmTests --filter "Category=Vm"`
- Result: **31 passed, 0 failed, 0 skipped** (the 26 M1/M2 tests plus 5 network tests). Unit tests (`Category!=Docker`): 113 passed, 0 skipped.

| M3 checkbox | Test | Result |
|---|---|---|
| The nginx sample answers on `http://127.0.0.1:8080` and is not reachable from another machine | `NetworkTests.NginxSampleAnswersOnLoopbackOnly` | passed. It runs `samples/Nginx` in its own console and GETs the nginx welcome page. The only listener on 8080 is `127.0.0.1:8080`. Connections to this machine's LAN addresses (192.168.50.214, 172.31.16.1) on 8080 fail. Ctrl+C stops the sample cleanly. "Another machine" is tested from this machine's LAN addresses, not from a second machine; a socket bound to 127.0.0.1 can't accept remote connections. |
| No Windows Firewall prompt | same test, in part | The listener is loopback only and no firewall rule mentions `openvmm.exe`. passed. The owner watched the screen while running `dotnet run --project samples\Nginx` and browsing to it (2026-12-22): no prompt appeared. |
| DNS and HTTPS | `NetworkTests.GuestResolvesDnsAndDownloadsOverHttps` | passed: `nslookup dl-cdn.alpinelinux.org`, `wget https://example.com/`, `apk update` |
| TCP and UDP forwarding, port 0, port in use, `Network = null` | `NetworkTests.TcpAndUdpAreForwardedAndPortZeroPicksAPort`, `HostPortInUseFailsStartWithThePortNumber`, `NullNetworkMeansNoNetworkDevice` | passed. Port 0 resolved to free ports and both echoes came back. The port-in-use error reads "Host port 127.0.0.1:<port>/tcp is already in use, or reserved by Windows, …", with no openvmm process or run directory left. `Network = null` gives only `lo` (and the kernel's `sit0` stub), with no Ethernet device. |

## 2026-12-22: Host loopback access (patched OpenVMM)

- Host: Windows 11 Home build 26300.10251, x64
- Runtime: openvmm `ea38b801` + patch set `pec14eb3e` (patch 0001, built with `third_party\openvmm\build.ps1`), kernel 6.18.70-2, agent protocol 2
- OpenVMM: `cargo test -p openvmm_entry --lib` in the patched tree: **195 passed**, including the new `pcie_virtio_net_nic_id_registers_consomme_control`.
- Unit tests: **116 passed**, 0 skipped.
- VM tests (`Category=Vm`): **33 passed, 0 failed, 0 skipped** (twice; the second run while the Rust tests loaded the machine).

| What | Test | Result |
|---|---|---|
| `AllowHostAccess` reaches the host's loopback by name | `NetworkTests.AllowHostAccessReachesHostLoopbackByName` | passed. `host.vm.internal` resolves to an address in the guest subnet, and a server on the host's `127.0.0.1` answers through it. |
| With `AllowHostAccess` off, the host's loopback opens after a forwarded connection (recorded limit) | `NetworkTests.WithoutAllowHostAccessHostLoopbackOpensAfterAForwardedConnection` | passed. No answer from `.254` before; an answer after the host connected to a forwarded port. An earlier run failed once under load, before the "after" check retried: consomme creates the mapping when it accepts the host's connection, which can lag. |
| Exec after Exec (agent fix) | whole suite | No more "Reading is already in progress"; it had appeared in the exploratory runs before the fix. |

## 2026-12-22: M4 file shares

- Host: Windows 11 Home build 26300.10251, x64. Only volume: C: (NTFS).
- Runtime: openvmm `ea38b801` + patch set `pec14eb3e`, kernel 6.18.70-2, agent protocol 2 with virtio-fs mounts
- Unit tests: **146 passed**, 0 skipped (30 new: `SharePlanTests`, `WindowsShareRootTests`).
- VM tests (`Category=Vm`): **49 passed, 0 failed, 8 skipped**. The 8 skipped are `NonNtfsShareTests`, which need a FAT32 or exFAT folder in `MICROVM_TEST_NONNTFS_DIR`; they are **not** passes.

| M4 checkbox | Test | Result |
|---|---|---|
| Reusable suite: create, read, write, rename, delete, symlinks, `chmod`, large files, 10,000 small files, Unicode names | `Shares.LocalShareTests` (the abstract `ShareSuite` on an NTFS temp folder) | passed, 8 tests. Large files: 1 GiB from the guest and 300 MiB from the host with matching SHA-256, plus a write at an offset past 5 GiB. 10,000 files each way in about 38 s. Also checks that mount points are created inside the image (`/var/run/x` appears at `/run/x`). |
| Read-only shares survive a guest-root remount | `ShareSuite.ReadOnlyShareCantBeChangedEvenAfterRemountingReadWrite` | passed. After `mount -o remount,rw`, `/proc/mounts` shows `rw`, and all 8 kinds of write still fail with "Read-only file system". The host folder is unchanged. |
| Windows cases: paths over 260 characters, locked files, invalid names, non-NTFS volume | `Shares.WindowsShareTests`, `Shares.NonNtfsShareTests` | 3 of 4 passed: a share root of over 280 characters with host paths over 600; `FileShare.None` gives prompt `EACCES`; 13 names Windows doesn't allow round-trip. Non-NTFS: not run here (no such volume); see "M4 non-NTFS volume" below. Also recorded: names differing only in case collide (`CaseOnlyDifferencesCollide`). |
| Escape tests done and recorded | `Shares.ShareEscapeTests` | passed; results in `docs/decisions.md` ("M4 file shares"). Nothing outside the share was reachable. |
| (extra) Start and stop | `Shares.ShareLifecycleTests` | passed: writes are on the host once `StopAsync` returns; bad options fail before booting; a mount point that is a file in the image fails start with the path named, leaving no process or run directory. |

## 2026-12-22: Committed openvmm.exe (path-remapped build)

- Host: Windows 11 Home build 26300.10251, x64.
- Runtime: the committed `third_party/openvmm/prebuilt/ea38b801-pec14eb3e/win-x64/openvmm.exe` (same commit and patch set, rebuilt with local paths remapped), kernel 6.18.70-2, agent protocol 2.
- VM tests (`Category=Vm`): **49 passed, 0 failed, 8 skipped** (the same 8 `NonNtfsShareTests`; **not** passes).

## 2026-12-22: M4 non-NTFS volume

- Host: Windows 11 Home build 26300.10251, x64. Volumes: C: (NTFS) and R: (exFAT, a 16 GB expandable VHDX made with diskpart).
- Runtime: committed openvmm `ea38b801-pec14eb3e`, kernel 6.18.70-2, agent protocol 2.
- `MICROVM_TEST_NONNTFS_DIR=R:\t`.
- First run of `NonNtfsShareTests`: 6 passed, 2 failed, as expected: `Symlinks` (`ln -s` gives "Operation not permitted") and `ChmodAndChownAreKept` (modes read `777`). The suite now checks exFAT's fallback on such volumes (see `docs/decisions.md`, "M4 file shares").
- Full VM suite (`Category=Vm`): **57 passed, 0 failed, 0 skipped** in 7 min. Unit tests: **146 passed**.
- M4 box "Windows cases … a non-NTFS volume": ticked. All four M4 boxes are now ticked.

## 2026-12-22: M5 EROFS and caching

- Host: Windows 11 Home build 26300.10251, x64. Volumes: C: (NTFS), R: (exFAT test volume).
- Runtime: committed openvmm `ea38b801-pec14eb3e`, kernel 6.18.70-2 (unchanged: it already had EROFS with xattrs and overlayfs), agent 11.7 MB with the EROFS/overlay mount. EROFS format 1, initramfs format 3.
- `MICROVM_TEST_NONNTFS_DIR=R:\t`. Every VM test now boots from an EROFS disk unless it asks for the initramfs.
- Unit tests (`Category!=Vm`, Docker for Linux available): **160 passed**, 0 skipped.
- VM tests (`Category=Vm`): **64 passed, 0 failed, 0 skipped** in 7 min. The first full run had 1 failure, `BootsAlpineFromDockerSaveFileToShell`: `docker save alpine` saved two tags of one image (alpine:3.22, pulled by the new fsck tests, and alpine:latest), and the library refuses archives with two images. The test now saves `alpine:latest`; the rerun above is after that fix.

| M5 checkbox | Test | Result |
|---|---|---|
| Images pass `fsck.erofs` and mount with content identical to M1's output | `ErofsFsckTests` (Docker, erofs-utils 1.8.6), `ErofsTests.ContentMatchesTheInitramfsBoot` | passed. fsck passes for alpine, debian:stable-slim and nginx:alpine, and `--extract` matches the flattened tree. In VMs, the EROFS boot and the initramfs boot list the same tree (type, mode, owner, mtime, size, link count, SHA-256, link targets): alpine 519 entries, nginx:alpine 2125, debian:stable-slim 3272. Ignored: the files the agent writes in /etc, and the mtime of /etc and of the proc/sys/dev/tmp mount points. This test found the initramfs root-mtime bug (see decisions). |
| `ping` as non-root with file capabilities | `ErofsTests.PingWorksForANonRootUserThroughAFileCapability` | passed. alpine plus a layer with a copy of busybox carrying `security.capability` = cap_net_raw+ep: as `nobody` it pings 127.0.0.1 (1 received); the image's own `/bin/ping` fails with "permission denied (are you root?)". |
| A 1 GB image starts with 512 MB | `ErofsTests.AGigabyteImageStartsWith512MbOfMemory` | passed. alpine plus a 1 GiB file, `MemoryMb = 512` (`free -m`: 465 total, 402 free); `sha256sum` of the file in the guest matches. |
| Second start skips conversion | `ImagePipelineTests.ASecondPrepareSkipsConversion`, `ErofsTests.ASecondStartReusesTheConvertedImage` | passed. The pipeline reports no conversion the second time; end to end, the cached `.img` is not rewritten by the second start. |

## 2026-12-22: M6 packages

- Host: Windows 11 Home build 26300.10251, x64. Windows Sandbox is not available on Home, so there was no clean VM.
- Packages from `build\pack.ps1`: `MicroVM.NET` 0.1.0-preview.1 (0.3 MB) and `MicroVM.NET.Runtime.win-x64` 0.1.0-preview.1 (29.5 MB), with the same runtime as M5.
- Consumer: a new `dotnet new console` project outside the repository (the template picked `net11.0`), with a `nuget.config` that has only the local package folder and nuget.org and an empty `globalPackagesFolder`, and no `MICROVM_*` variables. `dotnet add package MicroVM.NET --prerelease` was the only setup. The app boots `nginx:alpine` with a forwarded host port 0 and a read-only share, runs `uname -a`, fetches the shared page over HTTP and stops the VM.
- Repository: unit tests **160 passed**. VM tests **64 passed, 0 failed, 0 skipped** (exFAT at `R:\t`) with the packaging changes.

| Check | Result |
|---|---|
| Package contents and nuspecs | `MicroVM.NET`: `lib/net10.0` has MicroVM, Hosting, Images, OpenVmm and Protocol dlls plus `MicroVM.xml`; depends on `MicroVM.NET.Runtime.win-x64` (same version), Google.Protobuf, Grpc.Core.Api, Grpc.Net.Client and ZstdSharp.Port; licence `MIT`. Runtime: `runtimes/win-x64/native/{openvmm.exe, vmlinux, init}`, `VERSIONS.txt`, `licenses/` (kernel GPL-2.0, config, SOURCE, source offer; OpenVMM licence and patch list; LICENSE; notices); licence `MIT AND GPL-2.0-only`. |
| `dotnet run` (build layout, files under `runtimes/win-x64/native/`) | passed, as the owner's admin account without elevation |
| `dotnet publish -r win-x64` (files in the app folder) | failed first: `RuntimeAssets` did not look in the app folder. Passed after adding it. |
| Standard user | passed. The published app run with `runas` as a new local account `mvmtest` that is only in Users (not Administrators). Its new profile had an empty image cache, so `nginx:alpine` was pulled and converted from scratch. |
| Dependencies a clean Windows lacks | none found for `openvmm.exe`: it imports Windows system DLLs, the Universal CRT (`api-ms-win-crt-*`, part of Windows) and the hypervisor DLLs, not `vcruntime140.dll`. The app needs the .NET runtime it targets. |

Not tested here: a freshly installed Windows 11 with nothing else on it (no Visual Studio, SDKs or redistributables). See the next entry.

## 2026-12-22: M6 on another machine

- Run by the owner on a second Windows 11 x64 machine, not the development machine, with `HypervisorPlatform` on: a new console project with only `dotnet add package` works. **Passed.** (Owner's report; Windows 11 26H2.)

## 2026-12-22: Native AOT

- Host: Windows 11 Home build 26300.10251, x64. SDK 10.0.405, ILCompiler 10.0.16, MSVC linker from Visual Studio 18.
- Before the fix, a `PublishAot` app using the package got IL2026 and IL3050 from the reflection-based `JsonSerializer.Deserialize<T>` in `MicroVM.Images` (the only trim or AOT warnings), and crashed on the first image pull: "Reflection-based serialization has been disabled for this application".
- After switching to a source-generated `JsonSerializerContext` and marking the host assemblies `IsAotCompatible`: solution build 0 trim or AOT warnings; unit tests **153 passed** (`Category!=Vm&Category!=Docker`).
- Package consumer (the M6 console app with `PublishAot`, a repacked package and an empty package folder): publish 0 warnings, `aot.exe` 10.5 MB; booted `nginx:alpine`, `uname -a` through the agent, read-only share over a forwarded port, stop: **exit 0**.
- `tests/AotSmoke` (`dotnet publish tests/AotSmoke -c Release -r win-x64 -o artifacts/aot`): 0 warnings, 10.7 MB; the same checks, **exit 0**.

## 2026-12-22: M7 runtime package for linux-x64

- Host: WSL2 Ubuntu 26.04 (kernel 6.18.33) on Windows 11 Home build 26300, KVM. SDK 10.0.405.
- Packages from `build\pack.ps1` on Windows: `MicroVM.NET` 0.3 MB, `MicroVM.NET.Runtime.linux-x64` 31 MB, `MicroVM.NET.Runtime.win-x64` 29.5 MB.
- A new console app outside the repository, with a local package source and an empty package cache, `dotnet add package MicroVM.NET --prerelease`: build copies `runtimes/linux-x64/native/{openvmm, vmlinux, init}` (and `runtimes/win-x64/`); `dotnet run` booted alpine and ran `uname -a`: **exit 0**. `publish -r linux-x64` puts the three files in the app folder only; the published app did the same: **exit 0**.
- Execute permission: NuGet extracted openvmm as `rwxr--r--`, so nothing needed fixing. With `chmod a-x` the app set it back (`rwxr-xr-x`) and booted; with openvmm owned by root and mode 644 it failed with `VmFailedException`: "openvmm could not be started: … has no execute permission, and adding it failed (…). Run: chmod +x …".

## 2026-12-22: M7 arm64

- Host: Raspberry Pi 5, 4 GB, Debian 13 (trixie), kernel 6.12.62+rpt-rpi-2712 with **16K pages**, GIC-400, KVM. SDK 10.0.405.
- Runtime: openvmm `ea38b801` + patch set `p5c868497`, cross-compiled for aarch64 in a LinuxBuild VM (glibc 2.34 or newer); kernel 6.18.70-2 `Image` (4K pages, 26 MB after trimming the defconfig's SoC platforms and VM-less hardware; 70 MB before); agent `linux-musl-arm64` (static AOT, 12 MB), published in Docker on the Pi.
- Smoke test: the Run sample booted alpine; `uname -a` gave `aarch64`, 8 PCI devices, `wget` over the NAT network worked. The 16K-page host runs the 4K-page guest unchanged.
- Command: `dotnet test tests/MicroVM.VmTests --filter "Category=Vm" -- xUnit.ParallelizeTestCollections=false`, started with `sudo systemd-run --uid=home`, `TMPDIR` on the SD card, exFAT volume from `build/setup-test-volume.sh` at `/mnt/microvm-exfat/t`.
- Result: **62 passed, 1 failed, 5 skipped** (Windows-only), 14.4 min. The failure, `NetworkTests.NginxSampleAnswersOnLoopbackOnly`, was a race in the Nginx sample: Ctrl+C arrived while it ran `nginx -v` outside its `try`, so it exited without "Stopped.". Fixed; the test then passed 3 runs out of 3. Every test that runs on Linux has passed on arm64, the exFAT share suite included, though not all in one run.
- Unit tests: Windows 195 passed, 3 skipped; WSL2 Ubuntu (x64) 187 passed, 11 skipped.

Found on the way, none in the library's arm64 code:

| Problem | Cause | Fix |
|---|---|---|
| The Pi froze twice during runs | `llama-server` (a service of the owner's) held 3.6 GB with `--mlock`; parallel VMs filled the rest | owner had it disabled; VM tests run one collection at a time on the Pi |
| Ctrl+C tests failed in the first runs | the run was started with `nohup sh … &`; a non-interactive shell starts background jobs with SIGINT ignored, and the samples inherited it (`SigIgn` 0x1006) | started from systemd instead |
| `AGigabyteImageStartsWith512MbOfMemory`: no space left | the Pi's `/tmp` is a 2 GB tmpfs | `TMPDIR` on the SD card |
| Two EROFS tests refused their image | the test fixture wrote `architecture: amd64`; the docker save test pulled `--platform linux/amd64` | both use the host's platform |
| Kernel build failed | the arm64 defconfig's Qualcomm DRM driver needs Python to build | DRM, sound and media off |
| Agent | `O_DIRECTORY` (0x4000 on arm64), `rt_sigaction` (134) and the console (`ttyAMA0`) were x86_64 values | picked by architecture |

The Pi also logged undervoltage once (EXT5V 4.89 V); a 5 V / 5 A supply is recommended for it.

## 2026-12-22: kernel 6.18.70-3 (hardware trim on both architectures)

- Change: the hardware a VM lacks (DRM, AGP, sound, media, radios, USB, MMC, physical NICs and disks, firmware co-processors, KVM, Xen) is off in `kernel/config/common.config`, so for x64 too. x64 `vmlinux` 32.7 MB instead of 44 MB (235 fewer built-in options), built in 3.2 min. The arm64 `Image` is byte for byte the one tested on the Pi (only the build number changed), so the M7 arm64 run stands.
- Windows 11 Home build 26300, x64, exFAT at `R:\t`: VM tests **64 passed, 0 failed, 4 skipped** (Linux-only), 7.5 min.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: VM tests **62 passed, 0 failed, 6 skipped** (5 Windows-only, and the `docker save` test: no Docker there), 6.3 min.

## 2026-12-24: Faster start

- Runtime: openvmm `ea38b801` + patch set `p8a21c0a8` (patch 0004), kernel 6.18.70-6, agent protocol 6.
- OpenVMM: `cargo test --lib` in the patched tree on Windows: consomme **197**, membacking **85**, openvmm_entry **195** passed, 0 failed.
- Windows 11 Home build 26300, x64: unit and Docker tests **306 passed, 4 skipped**; VM tests **82 passed, 0 failed, 13 skipped** (8 need the exFAT volume, which wasn't attached; 5 don't apply to this machine). The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **291 passed, 19 skipped**; VM tests **88 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: unit tests **298 passed, 12 skipped**; VM tests **88 passed, 0 failed, 7 skipped**.

## 2026-12-24: Readiness signals instead of polling

- Runtime: openvmm and kernel as above, agent protocol 7.
- Windows 11 Home build 26300, x64: unit and Docker tests **302 passed, 4 skipped**; VM tests **82 passed, 0 failed, 13 skipped** (as above). The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **287 passed, 19 skipped**. VM tests, first run: **76 passed, 12 failed, 7 skipped**. All 12 shared one VM, which died after a test closed a command's connection while the guest was still sending. `openvmm` panics in `virtio_vsock` ("connection should have been removed"), and does so with the previous library version too.
- WSL2, second run: **80 passed, 8 failed, 7 skipped**. The 8 are the exFAT share tests: WSL had restarted and the volume wasn't mounted. Run again on their own with it mounted, **8 passed**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: unit tests **294 passed, 12 skipped**; VM tests **88 passed, 0 failed, 7 skipped**.

## 2026-12-24: OpenVMM patch 0005 (closing a command early)

- Runtime: openvmm `ea38b801` + patch set `peee4b0e9`, kernel 6.18.70-6, agent protocol 7.
- OpenVMM: `cargo test -p virtio_vsock --lib` on Windows: **45 passed, 0 failed, 3 ignored** (upstream ignores them). The patch's two tests both panicked before the fix.
- `ClosingCommandsWhileTheyWriteKeepsTheVmRunning` on Windows: **failed 3 of 5 runs** without the patch, **passed 10 of 10** with it.
- Stress, 4 VMs at a time for 25 s, each going over `ExecAsync`'s output limit 20 times: **0 failures** in 25 VMs on Windows and 16 in WSL. Without the patch it crashed `openvmm` on both.
- Windows 11 Home build 26300, x64: unit and Docker tests **302 passed, 4 skipped**; VM tests **83 passed, 0 failed, 13 skipped** (8 need the exFAT volume, which wasn't attached; 5 don't apply to this machine). The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **287 passed, 19 skipped**; VM tests **89 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: unit tests **294 passed, 12 skipped**; VM tests **89 passed, 0 failed, 7 skipped**.

## 2026-12-24: OpenVMM patch 0006 (the app is killed)

- Runtime: openvmm `ea38b801` + patch set `p507edbf2`, kernel 6.18.70-6, agent protocol 7.
- OpenVMM: `cargo test -p openvmm_entry --lib` on Windows: **197 passed, 0 failed**.
- `ExitsCleanlyWhenTheAppIsGone` and `KillingTheHostProcessKillsOpenVmm` on Windows: both **failed** without the patch, **passed 5 of 5** with it.
- Windows 11 Home build 26300, x64: unit and Docker tests **302 passed, 4 skipped**; VM tests **84 passed, 0 failed, 13 skipped** (8 need the exFAT volume, which wasn't attached; 5 don't apply to this machine). The AOT smoke test passed. In a first run, `PrivateDirectoryIsRemovedAfterDispose` failed because the share tests ran at the same time in a second process: it expects no other VM to start meanwhile. That group passed when run again on its own.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **287 passed, 19 skipped**; VM tests **90 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: unit tests **294 passed, 12 skipped**; VM tests **90 passed, 0 failed, 7 skipped**.

## 2026-12-24: OpenVMM patch 0007 (network rules)

- Runtime: openvmm `ea38b801` + patch set `p71fc7dbd`, kernel 6.18.70-6, agent protocol 7.
- OpenVMM on Windows: `cargo test --lib` in `consomme` **205 passed, 0 failed**; `cargo test -p openvmm_entry --lib` **198 passed, 0 failed**.
- None of these hosts has a cloud metadata service at `169.254.169.254`, so here only `consomme`'s own tests prove that block.
- Windows 11 Home build 26300, x64, exFAT at `R:\t`: unit tests **321 passed, 0 failed, 11 skipped**; VM tests **94 passed, 0 failed, 6 skipped**. The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **313 passed, 0 failed, 19 skipped**; VM tests **93 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **93 passed, 0 failed, 7 skipped**. The unit tests weren't run there.

## 2026-12-24: OpenVMM moved to `ef9ac005`

- Runtime: openvmm `ef9ac005` (0.7.0, 39 commits newer) + patch set `pab2b0b36` (the same seven patches, rebased), kernel 6.18.70-6, agent protocol 7.
- OpenVMM's own tests for the patched crates (`--target=OpenVmmTest`): Windows **548 passed, 0 failed, 3 ignored**; Linux x64 in a VM **594 passed, 0 failed, 5 ignored**.
- Windows 11 Home build 26300, x64, exFAT at `R:\t`: unit tests **321 passed, 0 failed, 11 skipped**; VM tests **94 passed, 0 failed, 6 skipped**. The AOT smoke test passed and all samples build.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **313 passed, 0 failed, 19 skipped**; VM tests **93 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **93 passed, 0 failed, 7 skipped**. The unit tests weren't run there.

## 2026-12-24: kernel 6.18.71-1

- Runtime: openvmm `ef9ac005` + patch set `pab2b0b36`, kernel 6.18.71-1 (no changed options), agent protocol 7.
- Windows 11 Home build 26300, x64, exFAT at `R:\t`: unit tests **321 passed, 0 failed, 11 skipped**; VM tests **94 passed, 0 failed, 6 skipped**. The AOT smoke test passed and all samples build. VMs start as fast as with 6.18.70-6 (`start-time.cs`).
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **313 passed, 0 failed, 19 skipped**; VM tests **93 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **93 passed, 0 failed, 7 skipped**. The unit tests weren't run there.

## 2026-12-24: kernel 6.18.71-2 (arm64 trimmed)

- Runtime: openvmm `ef9ac005` + patch set `pab2b0b36`, kernel 6.18.71-2, agent protocol 7. The x64 kernel is byte for byte the one of 6.18.71-1, so its suites weren't repeated; a VM boots with it on Windows 11 Home build 26300.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **93 passed, 0 failed, 7 skipped**. The unit tests weren't run there. A start takes 95 ms instead of 735 ms (`start-time.cs`, median of 12).

## 2026-12-24: Clean-up and nine bug fixes

- Runtime: openvmm `ef9ac005` + patch set `pab2b0b36`, kernel 6.18.71-2, agent protocol 7 with a rebuilt agent.
- The three new exec tests in `ExecRobustnessTests` **failed** with the previous agent and **passed** with the new one, on Windows.
- Windows 11 Home build 26300, x64, exFAT at `R:\t`: unit and Docker tests **336 passed, 0 failed, 4 skipped**; VM tests **98 passed, 0 failed, 5 skipped**. The AOT smoke test passed and all samples build.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **321 passed, 0 failed, 19 skipped**; VM tests **96 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **96 passed, 0 failed, 7 skipped**. The unit tests weren't run there.

## 2026-12-25: Ten bug fixes and the exec rework

- Runtime: openvmm `ef9ac005` + patch set `pab2b0b36`, kernel 6.18.71-2, agent protocol 7 with a rebuilt agent.
- Windows 11 Home build 26300, x64, exFAT at `R:\t`: unit and Docker tests **362 passed, 0 failed, 4 skipped**; VM tests **106 passed, 0 failed, 5 skipped**. The AOT smoke test passed and all samples build.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **347 passed, 0 failed, 19 skipped**; VM tests **104 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **104 passed, 0 failed, 7 skipped**. The unit tests weren't run there.

## 2026-12-25: Temporary disks

- Runtime: openvmm `ef9ac005` + patch set `pab2b0b36`, kernel 6.18.71-2, agent protocol 8. These are the runs after the review fixes.
- `AStopWithBusyProcessesLeavesACleanFileSystem` **failed** with the agent from before the review, and **passed 6 of 6** with the new one, on Windows.
- Windows 11 Home build 26300, x64, without the exFAT volume: unit and Docker tests **381 passed, 0 failed, 4 skipped**; VM tests **108 passed, 0 failed, 14 skipped** (9 need the exFAT volume, among them the refusal of a temporary disk there; 5 don't apply to this machine). `PrivateDirectoryIsRemovedAfterDispose` failed at first because other groups ran at the same time, and passed on its own. The AOT smoke test passed and all samples build.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **364 passed, 0 failed, 21 skipped**; VM tests **115 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **115 passed, 0 failed, 7 skipped**. The unit tests weren't run there.

## 2026-12-25: OpenVMM patch 0008, faster commands and `MicroVM.Debug`

- Runtime: openvmm `ef9ac005` + patch set `pc54e0e36` (patch 0008 is new), kernel 6.18.71-2, agent protocol 8 with a rebuilt agent.
- OpenVMM's own tests for the patched crates (`--target=OpenVmmTest`): Windows **549 passed, 0 failed, 3 ignored**; Linux x64 in a VM **595 passed, 0 failed, 5 ignored**. The new `guest_data_restores_credit` **failed** without the fix and **passed** with it, on Windows.
- Windows 11 Home build 26300, x64, without the exFAT volume: unit and Docker tests **381 passed, 0 failed, 4 skipped**; VM tests **108 passed, 0 failed, 14 skipped** (9 need the exFAT volume, 5 don't apply to this machine). The AOT smoke test passed and all samples build.
- WSL2 Ubuntu 26.04 on KVM, exFAT at `/mnt/microvm-exfat/t`: unit tests **364 passed, 0 failed, 21 skipped**; VM tests **115 passed, 0 failed, 7 skipped**.
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **115 passed, 0 failed, 7 skipped**. Unit tests, run there for the first time: **370 passed, 2 failed, 13 skipped**. `WhenCancelledHalfwayItLeavesNoFile` and `E2fsckFindsNoErrors` make an 8 TiB sparse file, and the Pi's ext4 lacks `huge_file`, so it refuses files of 2 TiB or more (`truncate -s 2T` fails too).

## 2026-12-25: Registry logins

- Runtime: openvmm `ef9ac005` + patch set `pc54e0e36`, kernel 6.18.71-2, agent protocol 8.
- Windows 11 Home build 26300, x64, without the exFAT volume: unit and Docker tests **414 passed, 0 failed, 4 skipped**; VM tests **108 passed, 0 failed, 14 skipped** (9 need the exFAT volume, 5 don't apply to this machine), in three groups, of which two ran at the same time. The AOT smoke test passed and all samples build.
- By hand, against `registry:2` in Docker with Basic authentication, and with tokens from `cesanta/docker_auth`: VMs booted from a private image in each with the right login, and were refused without a login, with a wrong password and with another registry's login. No message showed the password. Anonymous pulls from Docker Hub, GHCR and Quay still work.
- `RegistryTests` came afterwards and replaces that check by hand: it runs `registry:3` (CNCF Distribution 3.1.5) in a VM, with Basic authentication and with tokens signed by the test. **2 passed** on Windows. Both **failed** when the token cache ignored the login, and when the login was never used.
- WSL2 Ubuntu 26.04 on KVM: unit tests **397 passed, 0 failed, 21 skipped**; `RegistryTests` and `BootTests` **6 passed, 0 failed, 1 skipped** (needs Docker). The other VM tests weren't run there.
- Not run: the Raspberry Pi, and a login at a hosted registry such as GHCR or Docker Hub.

## 2026-12-25: Fixes from the code reviews

- Runtime: openvmm `ef9ac005` + patch set `pc54e0e36`, kernel 6.18.71-2, agent protocol 8 with a rebuilt agent.
- Windows 11 Home build 26300, x64, without the exFAT volume: unit and Docker tests **430 passed, 0 failed, 4 skipped**; VM tests **112 passed, 0 failed, 14 skipped** (9 need the exFAT volume, 5 don't apply to this machine).
- With the library from before the fixes, 13 of the new or changed unit test cases **failed**, and so did both cases of `HardLinksOfEveryKindAreOneInode`.
- The AOT smoke test passed. Not run: WSL2, the Raspberry Pi and the sample builds.

## 2026-12-26: M8, macOS on virtio-fs (patch 0011)

- Runtime: openvmm `ef9ac005` + patch set `p9646b074` (patches 0009–0011 are new), kernel 6.18.71-2, agent protocol 8.
- OpenVMM's own tests for the patched crates: macOS (`lxutil` and `virtiofs`) **109 passed, 0 failed**; Windows
  (`--target=OpenVmmTest`) **705 passed, 0 failed, 6 ignored**; Linux x64 in a VM **710 passed, 0 failed, 5 ignored**.
  The new `read_dir_resumes_while_entries_are_deleted` passed on all three.
- MacBook Air (Apple M1, 8 GB), macOS 27.3.1 (26C91), exFAT at `/Volumes/MVMEXFAT/t` (a sparse disk image): unit tests
  **417 passed, 0 failed, 22 skipped**; VM tests **118 passed, 0 failed, 8 skipped** (4 Windows file system cases, NTFS
  junctions, 2 nested virtualization, and the `docker save` boot, as there is no Docker).
- Windows 11 Home build 26300.10251, x64: unit and Docker tests **434 passed, 0 failed, 5 skipped** (the 3 Docker comparisons
  failed over SSH, where Docker's credential helper has no logon session, and passed when the owner ran them at the
  desktop); VM tests **112 passed, 0 failed, 14 skipped**, then with the exFAT volume at `R:\t` the 9 exFAT tests
  **9 passed, 0 failed**. The 5 still skipped don't apply to Windows.
- WSL2 Ubuntu 26.04 (kernel 6.18.33) on KVM, no exFAT volume: VM tests **110 passed, 0 failed, 16 skipped** (9 need the
  exFAT volume, 5 Windows cases, the `docker save` boot, and the nested virtualization refusal).
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **119 passed, 0 failed, 7 skipped**.
- Package, on the Mac: `--target=Pack` built all five packages (the x64 agent copied from Windows). A new console project
  outside the repository, with a `nuget.config` that has only the local package folder and nuget.org and an empty
  `globalPackagesFolder`, `dotnet add package MicroVM.NET --prerelease`: `dotnet run` booted `nginx:alpine` with a
  forwarded port 0 and a read-only share, ran `uname -a` and fetched the shared page: **passed**. `publish -r osx-arm64`
  and the published app did the same: **exit 0**. The `openvmm` in the app keeps its ad hoc signature and the
  `com.apple.security.hypervisor` entitlement; no `openvmm` process was left afterwards.
- Not run: the AOT smoke test on macOS, and CI's VM jobs.

## 2026-12-26: Fixes from the M8 reviews

- Runtime: openvmm `ef9ac005` + patch set `p6403c04c` (patches 0009–0011 changed), kernel 6.18.71-2, agent protocol 8.
- OpenVMM's own tests for the patched crates: Windows (`--target=OpenVmmTest`) **755 passed, 0 failed, 6 ignored**;
  Linux x64 in a VM **761 passed, 0 failed, 5 ignored**; Linux arm64 in a container (`lxutil`, `virtiofs`,
  `net_consomme`, `virt_support_gic`) **170 passed, 0 failed**; macOS (`lxutil` 46, `virtiofs` 67, `virt_hvf` 8,
  `virt_support_gic` 49, `net_consomme` 7) **177 passed, 0 failed**. The new tests failed without their fixes: the FIFO
  open (it waited), and on Linux a second forward of one port (it bound).
- MacBook Air (Apple M1), macOS 27.3.1, exFAT at `/Volumes/MICROVM/t` (made by `test-volume.cs`): unit tests
  **420 passed, 0 failed, 22 skipped**, including the new `MacTempFileTests` (a process inherits only the disk it is
  given); VM tests **118 passed, 0 failed, 8 skipped**.
- Windows 11 Home build 26300.10251, x64, exFAT at `R:\t`: unit tests **427 passed, 0 failed, 15 skipped** (8 Docker
  tests, as Docker can't be reached from an SSH session, and 7 for Linux or macOS); VM tests **120 passed, 0 failed,
  6 skipped** (the `docker save` boot, and 5 for Linux or macOS).
- WSL2 Ubuntu 26.04 (kernel 6.18.33), no exFAT volume: VM tests **110 passed, 0 failed, 16 skipped** (9 need the exFAT
  volume, 5 Windows cases, the `docker save` boot, the nested virtualization refusal).
- Raspberry Pi 5 (arm64), exFAT at `/mnt/microvm-exfat/t`: VM tests **119 passed, 0 failed, 7 skipped** (4 Windows
  cases, 2 nested virtualization, NTFS junctions).

## 2026-12-27: Fixes from the agent's performance and hardening reviews

- Runtime: openvmm `ef9ac005` + patch set `p6403c04c`, kernel 6.18.71-2, agent protocol 8 (agent changed). The five new
  `AgentRobustnessTests` all failed on the old agent and pass on every host below.
- Windows 11 Home build 26300, x64, no exFAT volume, Docker not running: unit tests **427 passed, 0 failed, 16
  skipped**; VM tests **116 passed, 0 failed, 15 skipped** (9 need the exFAT volume, 4 for Linux or macOS, the
  `docker save` boot, the nested virtualization refusal). Run as four processes at once, then the `MeasurementTests`
  alone. `BootTests.PrivateDirectoryIsRemovedAfterDispose` and `ErofsTests.AGigabyteImageStartsWith512MbOfMemory`
  failed in the parallel run, because the processes share the image cache and the folder of running VMs; both classes
  passed when run again by themselves.
- WSL2 Ubuntu 26.04 (kernel 6.18.33) on KVM, no exFAT volume: VM tests **115 passed, 0 failed, 16 skipped**.
- Raspberry Pi 5 (arm64), no exFAT volume: VM tests **115 passed, 0 failed, 16 skipped**.
- Not run: macOS, the exFAT share tests, and the AOT smoke test.

## 2026-12-27: `ConnectAsync`

- Runtime: openvmm `ef9ac005` + patch set `p920dbfda` (patch 0012 is new), kernel 6.18.71-2, agent protocol 9 (agent
  changed). New: the 17 `ConnectTests`, and a start with `HTTP_PROXY` set, which fails without its fix.
- OpenVMM's own tests for the patched crates (`--target=OpenVmmTest`): Windows **756 passed, 0 failed, 6 ignored**;
  Linux x64 in a VM **764 passed, 0 failed, 5 ignored**; macOS **713 passed, 0 failed**, and 23 left out that fail there
  without our patches too (`third_party/openvmm/skipped-tests-macos.txt`). Two of the vsock tests fail on macOS without
  patch 0012.
- Windows 11 Home build 26300, x64, Docker running: unit tests **456 passed, 0 failed, 8 skipped**; VM tests **135
  passed, 0 failed, 14 skipped** (9 need the exFAT volume, 4 for Linux or macOS, the nested virtualization refusal). Run
  as three processes at once, then `BootTests`, `ErofsTests` and `MeasurementTests` in a fourth.
- WSL2 Ubuntu 26.04 (kernel 6.18.33) on KVM: unit tests **439 passed, 0 failed, 25 skipped**; VM tests **133 passed, 0
  failed, 16 skipped** (9 need the exFAT volume, 5 Windows cases, the `docker save` boot, the nested virtualization
  refusal).
- Raspberry Pi 5 (arm64): VM tests **133 passed, 0 failed, 16 skipped** (9 need the exFAT volume, 5 Windows cases, 2
  nested virtualization).
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **442 passed, 0 failed, 22 skipped**; VM tests **132 passed, 0
  failed, 17 skipped** (9 need the exFAT volume, 5 Windows cases, 2 nested virtualization, the `docker save` boot).
- On Windows, WSL and macOS also the Release build, the builds of the samples and tools, and the AOT smoke test:
  **exit 0**.
- The tests for data at the end of a connection depend on timing, so they ran more often, with 0 failures. The stop
  test: 18 runs on Windows, three at a time, 51 on the Mac and 10 on the Pi. The upload and early answer tests: 25 runs
  on Windows, 10 on the Pi and 5 on the Mac.
- `TempDiskTests.TheFileHasTheFullSizeAndIsGoneAfterDispose` can fail on macOS when another test reuses the descriptor
  number at that moment; seen once, in an earlier run. (Fixed on 2026-12-28: the test now also checks the file's size,
  which no other test uses.)
- Not run: the exFAT share tests on any host, unit tests on the Pi, and CI.

## 2026-12-28: terminals, guest files, failed starts, and many commands at once

- Runtime: openvmm `ef9ac005` + patch set `p98f5693d` (patches 0013 and 0014 are new), kernel 6.18.71-2, agent protocol
  10. All hosts ran the same code, after the access modifiers and primary constructors were added.
- OpenVMM's own tests for the patched crates (`--target=OpenVmmTest`): Windows **757 passed, 0 failed, 6 ignored**;
  Linux x64 in a VM **765 passed, 0 failed, 5 ignored**; macOS **715 passed, 0 failed**, and 23 left out
  (`third_party/openvmm/skipped-tests-macos.txt`).
- Windows 11 Home build 26300, x64, Docker running: unit tests **473 passed, 0 failed, 8 skipped**; VM tests **169
  passed, 0 failed, 15 skipped**, one of them the new `ManyConnectionsAtOnceAreAllAccepted` (`docs/decisions.md`). The
  AOT smoke test: **exit 0**. Samples, tools and build scripts build.
- WSL2 Ubuntu 26.04 on KVM: unit tests **456 passed, 0 failed, 25 skipped**; VM tests **168 passed, 0 failed, 16
  skipped**.
- Raspberry Pi 5 (arm64): VM tests **168 passed, 0 failed, 16 skipped**; unit tests **462 passed, 2 failed, 17 skipped**.
  `WhenCancelledHalfwayItLeavesNoFile` and `E2fsckFindsNoErrors` fail there because the SD card's ext4 has no
  `huge_file`, so it can't hold their files.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **459 passed, 0 failed, 22 skipped**; VM tests **167 passed, 0
  failed, 17 skipped**.
- `StartFailureTests` depends on timing, so it ran five more times on WSL and on the Pi: 0 failures. 200 commands at a
  time for 45 s on the Mac: 40,600 commands, 0 failures.
- `NetworkPlanTests.FindUnavailablePortNamesAPortInUse` failed once on macOS while other tests ran on the same Mac: it
  picks a free port, which another process can take first.
- Not run: the exFAT share tests on any host, the AOT smoke test on the other hosts, and CI.

## 2026-12-28: no doorbells on Windows (OpenVMM patch 0015)

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e` (patch 0015 is new), kernel 6.18.71-2, agent protocol 10.
- OpenVMM's own tests for the patched crates: Windows **757 passed, 0 failed, 6 ignored**; macOS **715 passed, 0
  failed**, and 23 left out. They don't cover the patched crate, `virt_whp`, which has no tests.
- Windows 11 Home build 26300, x64: unit tests **465 passed, 0 failed, 16 skipped**; VM tests **169 passed, 0 failed, 15
  skipped**. Docker wasn't running, so nine tests that need it are among the skipped ones.
- WSL2 Ubuntu 26.04 on KVM: unit tests **456 passed, 0 failed, 25 skipped**; VM tests **168 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **459 passed, 0 failed, 22 skipped**; VM tests **167 passed, 0
  failed, 17 skipped**.
- `ManyConnectionsAtOnceAreAllAccepted` ran 15 more times on Windows and in WSL, and 20 times on the Mac (there with
  patch set `p98f5693d`): 0 failures, and no `openvmm` left behind.
- Not run: the Raspberry Pi, the exFAT share tests, the AOT smoke test, OpenVMM's tests on Linux, and CI.

## 2026-12-28: host commands

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 11.
- Windows 11 Home build 26300, x64: unit tests **501 passed, 0 failed, 16 skipped**; VM tests **183 passed, 0 failed, 15
  skipped**. Docker wasn't running, so tests that need it are among the skipped ones. The AOT smoke test: **exit 0**, on
  an earlier commit of the branch.
- WSL2 Ubuntu 26.04 on KVM: unit tests **492 passed, 0 failed, 25 skipped**; VM tests **182 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **495 passed, 0 failed, 22 skipped**; VM tests **181 passed, 0
  failed, 17 skipped**.
- `HostCommandTests` depends on timing, so it ran more often: three times on Windows and five in WSL on an earlier commit
  of the branch, and five times on the Mac. 0 failures.
- `samples/host-commands.cs` works on Windows and on the Mac.
- Not run: the Raspberry Pi, the exFAT share tests, and CI.

## 2026-12-28: maintainability fixes

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 11.
- Windows 11 Home build 26300, x64: unit tests **503 passed, 0 failed, 16 skipped**; VM tests **184 passed, 0 failed, 15
  skipped**. Docker wasn't running, so tests that need it are among the skipped ones. The AOT smoke test: **exit 0**.
- WSL2 Ubuntu 26.04 on KVM: unit tests **494 passed, 0 failed, 25 skipped**; VM tests **183 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **497 passed, 0 failed, 22 skipped**; VM tests **182 passed, 0
  failed, 17 skipped**.
- `NetworkTests` changed after those runs and passed again on all three, 12 of 12. Four of them connect to a service on
  the machine's LAN address. On macOS they never found one before, so earlier runs there didn't check the LAN rules. In
  WSL nothing listens on that address, so a small server was started for them.
- OpenVMM's own tests for the patched crates, now with `net_backend_resources`: Windows **758 passed, 0 failed, 6
  ignored**; macOS **716 passed, 0 failed**, and 23 left out.
- The Linux x64 `openvmm`, built again with the changed `build-linux.sh`, is identical to the committed one.
- Not run: the Raspberry Pi, the exFAT share tests, OpenVMM's tests on Linux, and CI.

## 2026-12-28: every OS difference behind `IHostPlatform`

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 11.
- Windows 11 Home build 26300, x64: unit tests **510 passed, 0 failed, 18 skipped**; VM tests **184 passed, 0 failed, 15
  skipped**. Docker wasn't running, so tests that need it are among the skipped ones.
- WSL2 Ubuntu 26.04 on KVM: unit tests **503 passed, 0 failed, 25 skipped**; VM tests **183 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **506 passed, 0 failed, 22 skipped**; VM tests **182 passed, 0
  failed, 17 skipped**.
- After those runs, `TempDisk` was changed to close the image cache folder to other users when it creates that folder.
  The unit tests passed again on Windows and in WSL, and the temporary disk VM tests on Windows. In WSL a new cache
  folder now has mode 700; it had 755.
- Not run: the Raspberry Pi, the exFAT share tests, the AOT smoke test, and CI.

## 2026-12-28: the API before the first release

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 11.
- Windows 11 Home build 26300, x64: unit tests **520 passed, 0 failed, 18 skipped**; VM tests **188 passed, 0 failed, 15
  skipped**. Docker wasn't running, so tests that need it are among the skipped ones.
- WSL2 Ubuntu 26.04 on KVM: unit tests **512 passed, 0 failed, 25 skipped**; VM tests **187 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **515 passed, 0 failed, 22 skipped**; VM tests **186 passed, 0
  failed, 17 skipped**.
- The AOT smoke test passed on Windows. All samples build; `run`, `http-client` and `convert` were also run.
- After the Linux and macOS runs, `VmConnection` was changed to dispose its stream only once, with a unit test for it.
  The unit tests and `ConnectTests` passed again on Windows.
- Not run: the Raspberry Pi, the exFAT share tests, and CI.

## 2026-12-28: commands first, options after them

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 11.
- Windows 11 Home build 26300, x64: unit tests **521 passed, 0 failed, 18 skipped**; VM tests **188 passed, 0 failed, 15
  skipped**. Docker wasn't running, so tests that need it are among the skipped ones.
- WSL2 Ubuntu 26.04 on KVM: unit tests **514 passed, 0 failed, 25 skipped**; VM tests **187 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **517 passed, 0 failed, 22 skipped**; VM tests **186 passed, 0
  failed, 17 skipped**.
- The AOT smoke test passed on Windows, and all samples build.
- After those runs, the error for a terminal size out of range got the right parameter name. The unit tests passed again
  on Windows.
- Not run: the Raspberry Pi, the exFAT share tests, and CI.

## 2026-12-29: waiting helpers and kept connections

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64: unit tests **532 passed, 0 failed, 10 skipped**, those that need Docker included; VM
  tests **191 passed, 0 failed, 14 skipped**.
- WSL2 Ubuntu 26.04 on KVM: unit tests **517 passed, 0 failed, 25 skipped**; VM tests **189 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1, the exFAT share tests included: unit tests **519 passed, 0 failed, 22 skipped**;
  VM tests **197 passed, 0 failed, 8 skipped**.
- Raspberry Pi 5, Debian 13, the exFAT share tests included: unit tests **522 passed, 2 failed, 17 skipped**; VM tests
  **198 passed, 0 failed, 7 skipped**. The two failures are `WhenCancelledHalfwayItLeavesNoFile` and
  `E2fsckFindsNoErrors`: the SD card's file system can't hold files that large, which was so before.
- The Mac and the Pi ran before the last fixes to the agent (a late write at the end of a call, content that ends early,
  an answer that is too large) and the unit test for the first of them. Windows and WSL ran with them.
- The AOT smoke test passed on Windows, before those fixes.
- Two tests were changed because they relied on the old order of things.
  `AHostFileThatCannotBeReadGivesALinuxVmException` now has a real `openvmm`, which starts before the image is ready.
  `AnExecWhileTheGuestIsOutOfThreadsFailsAndTheVmKeepsRunning` first uses up the waiting helpers.
- Not run: the exFAT share tests on Windows and in WSL, and CI.

## 2026-12-30: test suite review, and no `Task.Delay` in tests

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64: unit tests **538 passed, 0 failed, 18 skipped**; VM tests **193 passed, 0 failed, 15
  skipped**.
- WSL2 Ubuntu 26.04 on KVM, the exFAT share tests included: unit tests **531 passed, 0 failed, 25 skipped**; VM tests
  **201 passed, 0 failed, 7 skipped**.
- MacBook Air (Apple M1), macOS 27.3.1, the exFAT share tests included: unit tests **534 passed, 0 failed, 22 skipped**;
  VM tests **200 passed, 0 failed, 8 skipped**.
- Raspberry Pi 5, Debian 13, the exFAT share tests and those that need Docker included: unit tests **537 passed, 2
  failed, 17 skipped**; VM tests **201 passed, 0 failed, 7 skipped**. The two failures are
  `WhenCancelledHalfwayItLeavesNoFile` and `E2fsckFindsNoErrors`: the SD card's file system can't hold files that large,
  which was so before. The agent was built on the Pi, in Docker, not cross-compiled as for a release.
- Docker wasn't available on the other three, so tests that need it are among the skipped ones there.
- `HostCommandsTests`, where a race was fixed, passed 40 of 40 runs on Windows and in WSL, and 60 of 60 on the Mac.
- The AOT smoke test passed on Windows.
- `FailedStartsLeaveNothingBehind` takes about 6 s on Windows: a start that is cancelled before `openvmm` has opened its
  management socket takes 5 s to end. On the Mac the cancel comes after that, and the test takes 0.6 s.
- Not run: the exFAT share tests on Windows, and CI.

## 2026-12-31: progress of a start

- Runtime: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64: unit tests **553 passed, 0 failed, 18 skipped**; VM tests **200 passed, 0 failed, 15
  skipped**. The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **546 passed, 0 failed, 25 skipped**; VM tests **199 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1, the exFAT share tests included: unit tests **549 passed, 0 failed, 22 skipped**;
  VM tests **207 passed, 0 failed, 8 skipped**.
- `samples/run.cs` showed the download and the disk in one line of a terminal, on Linux.
- Not run: the Raspberry Pi, the exFAT share tests on Windows and in WSL, the tests that need Docker, and CI.

## 2026-12-31: Linux builds with the released package

- Build VMs: `MicroVM.NET` 1.0.0 from nuget.org. Runtime under test: openvmm `ef9ac005` + patch set `p8c752d3e`, kernel
  6.18.71-2, agent protocol 12, with an agent that each host built in such a VM.
- The first build of a checkout without an agent passed on all four hosts, without Docker, and a VM booted with that agent.
- Windows 11 Home build 26300, x64: unit tests **553 passed, 0 failed, 18 skipped**; VM tests **200 passed, 0 failed, 15
  skipped**, as three processes at once, then `BootTests`, `ErofsTests` and `MeasurementTests` in a fourth. The AOT smoke
  test passed. Both kernels and both Linux `openvmm` files came out identical to the committed ones. OpenVMM's own tests
  passed in a Linux VM, 5 ignored.
- WSL2 Ubuntu 26.04 on KVM: unit tests **546 passed, 0 failed, 25 skipped**; VM tests **199 passed, 0 failed, 16
  skipped**, in the same four groups.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **549 passed, 0 failed, 22 skipped**; VM tests **197 passed, 1 failed,
  17 skipped**. `ConnectTests.WhatAServerSendsWhileTheVmStopsArrives` got 3,694,385 of 4,000,000 bytes, then passed five
  times when run alone. Most likely the test's fault, see "a stop test that could deadlock" below. The arm64 kernel and
  the Linux arm64 `openvmm` built too, with other bytes than the committed ones.
- Raspberry Pi 5, Debian 13: only the agent, in a VM with 2 GB, and a VM booted with it. The tests weren't run there.
- Not run: the exFAT share tests, the tests that need Docker, and CI.

## 2026-12-31: OpenVMM patch 0016 (fast transfers with programs on the same Windows PC)

- Runtime: openvmm `ef9ac005` + patch set `p610700ec` (patch 0016 is new), kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64, the exFAT share tests included: unit tests **553 passed, 0 failed, 18 skipped**; VM
  tests **209 passed, 0 failed, 6 skipped**. The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **546 passed, 0 failed, 25 skipped**; VM tests **199 passed, 0 failed, 16
  skipped**.
- MacBook Air (Apple M1), macOS 27.3.1, the exFAT share tests included: unit tests **549 passed, 0 failed, 22 skipped**;
  VM tests **207 passed, 0 failed, 8 skipped**.
- Raspberry Pi 5, Debian 13, the exFAT share tests and those that need Docker included: unit tests **552 passed, 2
  failed, 17 skipped**; VM tests **208 passed, 0 failed, 7 skipped**. The two failures are
  `WhenCancelledHalfwayItLeavesNoFile` and `E2fsckFindsNoErrors`, as before: the SD card's file system can't hold files
  that large.
- OpenVMM's own tests passed on Windows, on the Mac and in a Linux x64 VM.
- `io-speed.cs` on Windows, medians of 8 runs, before and after: uploads through a forwarded port 108 and 1,361 MB/s with
  one CPU, 186 and 1,526 with two; downloads 2,746 and 3,008, 1,955 and 1,930; a 1-byte echo 114 and 116 µs, 115 and 130.
- Not run: the exFAT share tests in WSL, the tests that need Docker on the other three hosts, and CI.

## 2026-12-31: cancelling a start early

- Runtime: openvmm `ef9ac005` + patch set `p610700ec`, kernel 6.18.71-2, agent protocol 12.
- Only the VM tests that the change affects: `OpenVmmExitTests`, `LifecycleTests`, `StartProgressTests`, `TempDiskTests`,
  `ContainmentTests` and `CtrlCTests`. **40 passed, 0 failed, 1 skipped** on each of Windows 11 Home build 26300 (x64),
  WSL2 Ubuntu 26.04 on KVM, a Raspberry Pi 5 (Debian 13) and a MacBook Air (Apple M1, macOS 27.3.1).
- The skipped one is `ADriveWithoutSparseFilesIsRefused`, which needs an exFAT volume. It passed on the Mac in a run of its
  own.
- `ACancelBeforeItListensEndsItAtOnce` is new. Without the change it failed in 3 of 3 runs on Windows (5.0 s for a cancel)
  and on the Mac (5.1 s). `FailedStartsLeaveNothingBehind` now takes about 1 s on Windows instead of 6.
- Not run: the other VM tests, the unit tests and CI.

## 2026-12-31: port forwards of IPv6 host addresses are refused

- Runtime: openvmm `ef9ac005` + patch set `p610700ec`, kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64: unit tests **557 passed, 0 failed, 18 skipped**; `NetworkTests` (VM) **13 passed, 0
  failed, 0 skipped**.
- MacBook Air (Apple M1), macOS 27.3.1: `NetworkPlanTests` (unit) **47 passed, 0 failed, 0 skipped**; `NetworkTests` (VM)
  **13 passed, 0 failed, 0 skipped**.
- A local web server on `127.0.0.1` on Windows, without a VM: a new `HttpClient` connection took 2.0 s to `localhost` and
  about 1 ms to `127.0.0.1`.
- Not run: the other VM tests, WSL2, the Raspberry Pi and CI.

## 2026-12-31: a stop test that could deadlock

- `ConnectTests.WhatAServerSendsWhileTheVmStopsArrives` read only after the server had exited, so all 4,000,000 bytes had to
  fit in the buffers in between, which Linux sizes as it goes. When they don't, the server blocks until the grace period
  of 10 s ends and is killed, and the host gets what had fitted. The test now reads while the server writes.
- Shown on Windows and on the Mac by sending more: each short read had a normal end and came with a server that exited
  after 10 s. As little as 4.2 MB fitted. With the guest's TCP buffers limited to 1 MiB, the old test failed on the Mac and
  the new one passed. That this is also why it failed in a full run there is likely, but not shown: that run's TRX file is
  gone.
- With the wait for unsent output taken out of the agent, the new test fails at 10 ms between reads (2 of 2 runs, on the
  Mac), so it still checks that wait.
- `ConnectTests`: **16 passed, 0 failed, 0 skipped** on each of Windows 11 Home build 26300 (x64), WSL2 Ubuntu 26.04 on KVM,
  a Raspberry Pi 5 (Debian 13) and a MacBook Air (Apple M1, macOS 27.3.1). The test alone then passed 10 of 10 runs on each.
- Runtime: openvmm `ef9ac005` + patch set `p610700ec`, kernel 6.18.71-2, agent protocol 12.
- Not run: the other VM tests, the unit tests and CI.

## 2026-12-31: files split by topic, repeated code shared

- Runtime: openvmm `ef9ac005` + patch set `p610700ec`, kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64, the exFAT share tests included: unit tests **557 passed, 0 failed, 18 skipped**; VM
  tests **210 passed, 0 failed, 6 skipped**, as three processes at once, then `BootTests`, `ErofsTests` and
  `MeasurementTests` in a fourth. The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **550 passed, 0 failed, 25 skipped**; VM tests **200 passed, 0 failed, 16
  skipped**, in the same four groups.
- MacBook Air (Apple M1), macOS 27.3.1, the exFAT share tests included: unit tests **553 passed, 0 failed, 22 skipped**;
  VM tests **208 passed, 0 failed, 8 skipped**.
- Speed with the agent from before and after, on Windows and the Mac: VM start and stop times are the same, and calls and
  transfers differ only by noise. On Windows, uploads through `ConnectAsync` were about 8% slower for whichever runtime
  was measured second, so both orders were run.
- An unused `using` and a comment changed after the Windows and Mac runs. The unit tests passed again on Windows, and the
  WSL runs had that change.
- Not run: the Raspberry Pi, the exFAT share tests in WSL, the tests that need Docker, and CI.

## 2026-12-31: a read limit, a smaller environment for openvmm and a cache folder of the app's choice

- Runtime: openvmm `ef9ac005` + patch set `p610700ec`, kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64: unit tests **565 passed, 0 failed, 18 skipped**; VM tests **203 passed, 0 failed, 7
  skipped**, as three processes at once, then `BootTests`, `ErofsTests` and `MeasurementTests` in a fourth. The AOT smoke
  test passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **558 passed, 0 failed, 25 skipped**; VM tests **202 passed, 0 failed, 16
  skipped**, in the same four groups.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **561 passed, 0 failed, 22 skipped**; VM tests **201 passed, 0 failed,
  17 skipped**. `NonNtfsShareTests` and `TempDiskTests` then ran with an exFAT volume: **20 passed, 0 failed, 0 skipped**.
- In WSL, an app with 26 environment variables, one of them a made-up secret, started a VM: `openvmm` had only
  `OPENVMM_LOG`.
- After these runs, three debugging variables were added to the ones `openvmm` keeps, and the test of that list became
  stricter. On Windows and in WSL the unit tests then passed again with the same counts, and `ImageCacheTests`,
  `TempDiskTests`, `OpenVmmExitTests` and `GuestFileTests` (VM) gave **32 passed, 0 failed, 1 skipped** on each. The Mac
  didn't run this version.
- Not run: the Raspberry Pi, the exFAT share tests on Windows and in WSL, the tests that need Docker, and CI.

## 2026-12-31: OpenVMM patch 0017 (requests that only a hostile guest sends)

- Runtime: openvmm `ef9ac005` + patch set `pcc1ddf1a` (patch 0017 is new), kernel 6.18.71-2, agent protocol 12.
- OpenVMM's own tests in the patched crates (`OpenVmmTest`): Windows **0 failed, 6 ignored** (3 need the right to create
  symlinks); Linux, as root in a VM, **0 failed, 5 ignored** (huge pages); macOS **762 passed, 0 failed, 0 ignored**. The
  hostile tests are 12 on Windows and 14 on Linux and macOS. On Windows, 60,000 random requests from each of four more
  seeds passed too, before the last two fixes.
- The Linux run found a bug that Windows had hidden: the parser allocated the 4 GiB that a request said its data had.
  Windows grants that, Linux refused it and the process ended.
- Windows 11 Home build 26300, x64: unit tests **565 passed, 0 failed, 18 skipped**; VM tests **204 passed, 0 failed, 6
  skipped**, in the usual four groups, and `NonNtfsShareTests` on the exFAT volume **8 passed**. The AOT smoke test
  passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **558 passed, 0 failed, 25 skipped**; VM tests **202 passed, 0 failed, 16
  skipped**, in the same four groups.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **561 passed, 0 failed, 22 skipped**; VM tests with an exFAT volume
  **210 passed, 0 failed, 8 skipped**.
- Not run: the Raspberry Pi (the arm64 Linux `openvmm` is built but untested), the exFAT share tests in WSL, the tests that
  need Docker, and CI.

## 2026-12-31: OpenVMM patch 0018 (no device files in shares)

- Runtime: openvmm `ef9ac005` + patch set `p6999ed9c` (patch 0018 is new), kernel 6.18.71-2, agent protocol 12.
- OpenVMM's own tests in the patched crates (`OpenVmmTest`): Windows **0 failed, 6 ignored**; Linux, as root in a VM,
  **0 failed, 5 ignored**; macOS, not as root, **763 passed, 0 failed**. The hostile tests are 13 on Windows and 15 on
  Linux and macOS. Only the Linux run was as root, where nothing but our check refuses the files.
- The new tests failed on Windows without the patch: `device_files_are_not_created` against the share server, and
  `DeviceFilesCantBeCreated` in a VM.
- Windows 11 Home build 26300, x64: unit tests **565 passed, 0 failed, 18 skipped**; VM tests **205 passed, 0 failed, 6
  skipped**, in the usual four groups, and `NonNtfsShareTests` on the exFAT volume **9 passed**. The AOT smoke test
  passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **558 passed, 0 failed, 25 skipped**; VM tests **203 passed, 0 failed, 17
  skipped**, in the same four groups. The app wasn't root there, so the VM test shows the host's refusal, not ours.
- MacBook Air (Apple M1), macOS 27.3.1: unit tests **561 passed, 0 failed, 22 skipped**; VM tests with an exFAT volume
  **212 passed, 0 failed, 8 skipped**. `/dev/console` is device 0:0 there.
- Raspberry Pi 5, Debian 13, the exFAT share tests and those that need Docker included: unit tests **564 passed, 2
  failed, 17 skipped**; VM tests **213 passed, 0 failed, 7 skipped**. The two failures, `WhenCancelledHalfwayItLeavesNoFile`
  and `E2fsckFindsNoErrors`, are the SD card's file system, which can't hold their files of 2 TiB and more. The Pi's
  `openvmm` has patch 0017 too, which it hadn't run before.
- Not run: the exFAT share tests in WSL, the tests that need Docker on hosts other than the Pi, and CI.

## 2027-01-01: chaos tests, and the two bugs they came with

- Runtime: openvmm `ef9ac005` + patch set `p6999ed9c`, kernel 6.18.71-2, agent protocol 12.
- Windows 11 Home build 26300, x64: unit tests **566 passed, 0 failed, 20 skipped**; VM tests **209 passed, 0 failed, 16
  skipped**. Afterwards one failure message in `ChaosTests` changed; it and `ConnectTests` ran again: **21 passed**. The AOT
  smoke test passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **561 passed, 0 failed, 25 skipped**; VM tests **208 passed, 0 failed, 17
  skipped**.
- Longer chaos runs, 40 s for each case, all passed: `ChaosTests` on Windows with seeds 2, 5 and 6 (232,000 calls) and on
  KVM with seeds 2 and 5 (149,000 calls), `ConnectChaosTests` in WSL with seeds 2 and 5 (214,000 calls).
- Raspberry Pi 5, Debian 13, the tests that need Docker included: unit tests **567 passed, 2 failed, 17 skipped**; VM tests
  **208 passed, 0 failed, 17 skipped**. The two failures are `WhenCancelledHalfwayItLeavesNoFile` and
  `E2fsckFindsNoErrors`, as before: the SD card's file system can't hold files of 2 TiB and more.
- After those runs, a review made the chaos tests stricter (only a connection that a call used itself excuses its failure)
  and fixed a false report of leaked processes. Bugs planted for both were missed or misreported before and are right now.
  The chaos tests then passed again with seeds 2 and 5: `ChaosTests` on Windows, 20 s for each case (67,000 calls), and on
  the Pi, 30 s (57,000 calls), and `ConnectChaosTests` on the Pi, 30 s (81,000 calls). The unit tests passed again on
  Windows with the same counts.
- MacBook Air (Apple M1), macOS 27.3.1, with the stricter chaos tests: unit tests **562 passed, 0 failed, 24 skipped**; VM
  tests **207 passed, 0 failed, 18 skipped**. `ChaosTests` passed with seeds 2 and 5, 30 s for each case (173,000 calls).
- With the old agent, `AServerThatDiesDuringAnUploadNeverLooksLikeANormalEnd` failed on Windows in each of three runs, with
  120 to 132 wrong ends in 500 connections, and so did three of the four cases of `ChaosTests`. `HelperCallTests` failed
  before its fix.
- `WhatAServerSendsWhileTheVmStopsArrives(msBetweenReads: 10)` passed in these runs, but on Windows it fails now and then,
  on `main` too: 2 of 6 runs alone, 3 of 4 on a busy machine. Not fixed here.
- Not run: the exFAT share tests, the VM tests that need Docker on hosts other than the Pi, and CI's VM jobs. CI's other
  jobs passed.
