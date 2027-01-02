# MicroVM.NET

.NET library that boots Docker images as Linux VMs, using OpenVMM as the VMM. **Windows 11 x64 was built first**, then Linux x64 and arm64, then macOS arm64. **Read `docs/SPEC.md` before any work.** It holds the design, decisions and milestones.

Maintainer skills live in `.claude/skills/` (`openvmm-update`, `kernel-update`, `nuget-publish`). Users' agents use `skills/microvm-net/SKILL.md`.

## Working rules

- **Behave the same on every host.** Windows, Linux and macOS should give the same results wherever they can: prefer the design that makes them alike, and document any difference that remains, with its reason.
- Work on one milestone at a time, in order. Its checkboxes in `docs/SPEC.md` section 13 are the definition of done. Tick one only after the test that proves it has passed.
- Phases 1 (Windows), 2 (Linux) and 3 (macOS) are done. Keep everything outside `IHostPlatform` free of APIs that only one OS has.
- Don't change a decision in `docs/SPEC.md` section 2 on your own. If evidence contradicts one, stop, show the evidence and propose an entry for `docs/decisions.md`.
- "Verified" facts in section 3 came from reading source, not from running it. If behaviour differs, trust what you observe and correct the spec.
- For OpenVMM behaviour, read the source at the pinned version in `third_party/openvmm/VERSION`. Don't rely on memory: its API changes between releases.
- The project is MIT licensed. Don't copy code from GPL projects, and ask before adding a dependency with a licence other than MIT, BSD or Apache-2.0.
- Never report a VM test as passing if it was skipped. Say which Windows build you ran on.
- Don't enable Windows features, change firewall rules or restart the machine yourself. Give the owner the command and wait.
- Read, search and write code only with the agent's file tools for reading, searching, listing, editing and writing files. Never do it through a shell: no Python, Perl, `sed`, `awk`, `cat`, heredocs, `Get-Content`, `Set-Content` or throwaway scripts. The shell is for running things: builds, tests, git and the commands below, formatters included.
- `skills/microvm-net/SKILL.md` is for users' agents, who download it from `main`. When the public API or `docs/guide.md` changes, update it too, and name the version that a new API needs.

## Code

- C#: `net10.0`, nullable enabled, warnings as errors, set for every project in `Directory.Build.props`. Public API is only what section 5 lists.
- Declare variables with their type, never `var`: `List<string> names = [];`, `Foo foo = new();`, `foreach (string s in ...)`. Use collection expressions and target-typed `new()`. `.editorconfig` enforces this in the build (IDE0008, IDE0090, IDE0028, IDE0300-0305); `var` stays only in patterns (`is var x`). Give a variable `?` only when it can really be null. `dotnet format style MicroVM.slnx --severity warn` applies the fixes, but check any `?` it adds: it copies `var`'s nullability.
- Write the access modifier on every type and member, `private` and `internal` too, except in interfaces (IDE0040).
- A constructor that only stores its parameters is a primary constructor (IDE0290). Keep a normal one where it does more, and a private one behind a factory method: a primary constructor cannot be private.
- Comments say what or why only when the code doesn't make it obvious: a line or two, never a wall of text. No milestone references (M1, "phase 1") in code; those belong in `docs/SPEC.md`.
- No null-forgiving operator (`x!`): the repository analyzer in `build/Analyzers` makes it error NNF001. Handle the null case: a check, `?? throw` with a clear message, or a non-nullable accessor. In tests, use `Require.NotNull` (`tests/Shared`).
- NuGet versions live only in `Directory.Packages.props` (central package management, exact versions, transitive pinning). `PackageReference` items carry no `Version`. The exception is samples: a sample pins its own packages (`#:package Name@1.2.3` with `#:property ManagePackageVersionsCentrally=false`), so it reads as one file. `build/build.cs` also pins its Cake SDK itself (`#:sdk`).
- No OpenVMM or protobuf types in public signatures.
- Every async method takes a `CancellationToken`. Nothing waits on the guest without a timeout or cancellation.
- Library code (`src/`, except the agent) puts `.ConfigureAwait(false)` on every await. CA2007 enforces it, including `await using`: write `FileStream f = new(...);` then `await using ConfiguredAsyncDisposable fScope = f.ConfigureAwait(false);` (or `await using (f.ConfigureAwait(false)) { ... }`). Tests and samples don't (xUnit1030).
- Every process, socket and temp directory has one owner that disposes it, including on failed starts.
- Check image contents and agent replies for errors and fail clearly. v1 runs trusted code only, so don't add sandbox hardening; see section 11.
- The product name may change. Keep it out of type names and use it only in the repository, package IDs and README.
- Agent (`src/MicroVM.Agent`): C#, Native AOT, static `linux-musl`. No trim or AOT warnings. It runs as PID 1, so never call `waitpid`, `fork` or handle SIGCHLD; see section 8.
- Test the agent as a published AOT binary. JIT runs can fail after `chroot`, because assemblies load late.

## Commands

```
dotnet build
dotnet test --project tests\MicroVM.UnitTests   # no hypervisor needed (the Docker tests skip without Docker; with MICROVM_REQUIRE_DOCKER=1, as CI sets on Ubuntu, they fail)
dotnet test --project tests\MicroVM.VmTests     # needs Windows Hypervisor Platform (KVM on Linux, Hypervisor.framework on macOS)
# Microsoft.Testing.Platform (global.json), not VSTest: add --filter-class "*ErofsTests", --filter-method "*Name" or
#   --output Detailed (lists passed tests). A filter that matches nothing fails the run (exit 8). Don't pass
#   --results-directory: Directory.Build.props sets it.
# arm64 VM tests run by hand on a Raspberry Pi 5 (4 GB; CI has no arm64 KVM): stage linux-arm64, copy the tree over (from a Mac: COPYFILE_DISABLE=1 tar, or its ._ files break the build), then
#   run the VM tests (they run one at a time) with TMPDIR on the SD card (/tmp is a 2 GB tmpfs), and start
#   them from a terminal or `sudo systemd-run --uid=$USER ...`, never `cmd &` from a script: that ignores SIGINT, and the Ctrl+C tests fail.
# macOS VM tests run by hand on an Apple silicon Mac: stage osx-arm64 (needs the arm64 agent), then run them as on other hosts.
# Every run writes a TRX file to artifacts\test-results\<project>\ (Directory.Build.props): failure messages, stack traces, test output and,
# for VmFailedException, the console tail. Read failures there; don't rerun to get them. CI uploads it when a job fails.
# Chaos tests (random calls at once; ChaosTests in a VM, ConnectChaosTests in one process, on Linux only): run them longer and with other
#   seeds after changing the protocol, the agent's calls or the host's side of them. 5 s and seed 1 if unset:
$env:MICROVM_CHAOS_SECONDS="60"; $env:MICROVM_CHAOS_SEED="2"; dotnet test --project tests\MicroVM.VmTests --filter-class "*.ChaosTests"
# ConnectChaosTests from Windows or a Mac, in a VM (build the unit tests first):
dotnet run --project build\LinuxBuild -- --share tests\MicroVM.UnitTests\bin\Debug\net10.0 /src mcr.microsoft.com/dotnet/runtime:10.0 -- sh -c "cd /src && MICROVM_CHAOS_SECONDS=60 dotnet MicroVM.UnitTests.dll -class '*ConnectChaosTests'"
$env:MICROVM_TEST_NONNTFS_DIR="R:\t"    # a folder on a FAT32/exFAT volume: runs the share suite there (else it skips)
dotnet run tests\Tools\test-volume.cs -- create   # makes that volume until the next restart and prints the line above; asks for admin rights itself (UAC, sudo)
#   Windows: exFAT VHDX -> R:\t. Linux: exFAT image -> /mnt/microvm-exfat/t (needs exfatprogs). macOS: sparse disk image -> /Volumes/MICROVM/t (no admin rights)
dotnet run tests\Tools\test-volume.cs -- remove   # undoes it (--keep-disk keeps the disk file). On Windows the disk lives under Program Files, where only administrators can write
dotnet csharpier format .               # format C# and MSBuild files (local tool: dotnet tool restore)
dotnet csharpier check .                # verify formatting

# Profiling (local tools: dotnet-trace, dotnet-counters, dotnet-gcdump)
dotnet build samples\run.cs -c Release -o artifacts\samples\run              # a JIT build of a sample to profile
dotnet dotnet-trace collect --profile gc-verbose -o x.nettrace -- artifacts\samples\run\run.exe nginx:alpine -- true
dotnet run tests\Tools\alloc-report.cs -c Release -- x.nettrace [topN]   # allocations by type and by MicroVM frame
dotnet dotnet-counters monitor -n serve                                         # live GC/heap counters of a running app
dotnet run tests\Tools\start-time.cs -c Release -- [--runs N] <old runtime folder> artifacts\runtime\win-x64   # VM start and stop times of staged runtimes, by phase (copy the old one before restaging; idle machine)
dotnet run tests\Tools\exec-speed.cs -c Release -- [--runs N] [--cpus N] [--only TEXT] <old runtime folder> artifacts\runtime\win-x64   # exec latency, stdin/stdout MB/s and temp disk speed of staged runtimes
dotnet run tests\Tools\io-speed.cs -c Release -- [--runs N] [--cpus N] [--only TEXT] <old runtime folder> artifacts\runtime\win-x64   # every kind of call: exec, files, ConnectAsync, a forwarded port, terminals, piped RunInteractiveAsync
#   These run staged runtimes with the library as it is now, so both must speak its protocol. After a protocol change, build the tool from main too (-o elsewhere) and compare the two programs.

# build\build.cs: a Cake app for what `dotnet build` can't make. Its header lists every target and option.
#   Its Linux builds (agent, kernel, Linux openvmm) run in a VM made by build\LinuxBuild with the released MicroVM.NET package
#   (version in Directory.Packages.props), not with src or the staged runtime. No Docker. They need the host's hypervisor.
dotnet run build\build.cs -- --target=OpenVmm     # openvmm.exe = pinned commit + patches -> third_party\openvmm\prebuilt\<commit>-<patch set>\win-x64\ (rerun, commit and Upload after changing a patch; needs Rust + MSVC, ~5 min)
dotnet run build\build.cs -- --target=OpenVmm --rid=linux-x64     # the same for Linux, in a VM (build-linux.sh; no Rust on the host; ~5 min) -> ...\linux-x64\openvmm
dotnet run build\build.cs -- --target=OpenVmm --rid=linux-arm64   # cross-compiled for arm64 in the same kind of VM (~6 min) -> ...\linux-arm64\openvmm. Commit it from an x64 machine, like the kernel below: an arm64 one gives other bytes
dotnet run build/build.cs -- --target=OpenVmm                     # on a Mac: osx-arm64, built natively (Rust, Xcode command line tools; checkout in ~/Library/Caches/microvm/ob) and signed ad hoc with the hypervisor entitlement (~3 min) -> .../osx-arm64/openvmm

# OpenVMM patches: edit the checkout in %LOCALAPPDATA%\microvm\ob\<commit> (~/Library/Caches/microvm/ob/<commit> on a Mac), then from there:
#   commit one patch at a time as step 2 of the openvmm-update skill does (the build applies them all without commits, so a
#   plain git diff has every patch in it). A patch file is its header, then git show --format= of its commit. Copy
#   openvmm\openvmm_ttrpc_vmservice\src\vmservice.proto to third_party\openvmm\vmservice.proto if it changed.
# Test: cargo test -p openvmm_entry --lib, or all the patched crates from the saved patches (resets that checkout, edits included):
dotnet run build\build.cs -- --target=OpenVmmTest   # OpenVMM's own unit tests on Windows or a Mac; --rid=linux-x64 runs them in a VM

dotnet run build\build.cs -- --target=Kernel      # guest kernel, in a VM -> kernel\prebuilt\<version>-<build>\x86_64\ (bump build= in kernel\VERSION first; commit and Upload after)
dotnet run build\build.cs -- --target=Kernel --arch=aarch64       # arm64 kernel, cross-compiled: a flat Image (4K pages) -> ...\aarch64\Image (~6 min). Commit it from an x64 machine: on an arm64 one the compiler has another name, so the bytes differ
dotnet run build\build.cs -- --target=KernelUpdate [--to=6.18.N]     # pins the newest release of the series, builds both, lists changed options, deletes the old build (~9 min; run it again after a failure)
# The built openvmm and kernel files are assets of the GitHub releases openvmm-<commit>-<patch set> and kernel-<version>-<build>, not in git (gitignored):
#   git has the SHA256SUMS and text files beside them. Stage downloads a missing one (plain HTTPS, no login) and checks its hash.
dotnet run build\build.cs -- --target=Upload      # adds the ones built here to their releases, with gh (logged in). Commit and push their SHA256SUMS first; run it on each machine that built some. Never replaces an asset. It publishes: only when the owner asks
dotnet run build\upstream.cs -- [--summary]      # newer kernel or OpenVMM versions, kernel security fixes we lack, OpenVMM's advisories; prints only (--post opens issues: the daily workflow `upstream` does that)
dotnet run --project build\LinuxBuild -- --share . /src ubuntu:24.04 -- sh -c "..."   # any Linux build in a VM, like docker run --rm -v. 4 GB of memory and a 60 GB temporary disk for what it writes outside the shares, as for the Linux builds above (--memory MB, --disk GB; 0 = guest memory)
# Build images are pinned by digest (build\build.cs, ci.yml), actions by commit, and the arm64 agent's
#   SDK by hash: update them together with global.json. Staging checks openvmm and the kernel against the SHA256SUMS
#   their builds write.
# On Windows, building any sample, the VM tests or AotSmoke stages the runtime itself (build\DevRuntime.proj): it rebuilds the
#   agent when it's missing or older than its source or build\build.cs, then restages, also when a staged file is missing. -p:MicroVMDevRuntimeBuild=false skips it (CI does).
dotnet run build\build.cs -- --target=Agent       # static AOT agent, in a VM -> artifacts\agent\linux-musl-x64\init (~1 min)
dotnet run build\build.cs -- --target=Agent --rid=linux-musl-arm64   # the arm64 agent, cross-compiled on x64 in .NET's arm64-musl cross image -> ...\linux-musl-arm64\init (~1 min); built natively on arm64 hosts (Pi, Mac). On the 4 GB Pi add --memory=2048
dotnet run build\build.cs -- --target=Stage       # openvmm + kernel + agent + licence files -> artifacts\runtime\<this host's rid> (the build runs it on Windows; by hand elsewhere)
dotnet run build\build.cs -- --target=Stage --rid=linux-x64          # or linux-arm64 or osx-arm64, which need the arm64 agent
dotnet run build\build.cs -- --target=Pack [--version-suffix=x]   # stage all four, then MicroVM.NET + MicroVM.NET.Runtime.{win-x64,linux-x64,linux-arm64,osx-arm64} nupkgs (and MicroVM.NET's symbols) -> artifacts\packages
dotnet run build\build.cs -- --target=Pack --publish       # packages for nuget.org: needs a clean, pushed commit and builds both agents from it. Version: one patch above the newest on nuget.org, or VersionPrefix (Directory.Build.props) if higher. Puts them in a draft GitHub release v<version> (gh, logged in), and prints the commands for the owner to run: the nuget.org push, then publishing the draft as "Latest"
dotnet publish tests\AotSmoke -c Release -r win-x64 -o artifacts\aot   # Native AOT check (warnings fail it; needs the MSVC linker; from Git Bash put vswhere's folder on PATH)
artifacts\aot\AotSmoke.exe                                              # boots nginx:alpine from the AOT app; exit 0 = pass (stage the runtime first)
# Samples: single-file apps (stage the runtime first; samples\Directory.Build.targets copies it next to them)
dotnet run samples\shell.cs -- alpine                     # sh in a terminal, like docker run -it (exit or Ctrl+D ends it; -- cmd... for another; writes go to a 10 GB temporary disk, --disk GB for another size, 0 = memory)
dotnet run samples\shell.cs -- --archive x.tar            # from a `docker save` file
dotnet run samples\shell.cs -- --kernel-arg loglevel=7 alpine   # debugging: extra kernel argument; --runtime DIR = LinuxVmOptions.RuntimeDirectory
dotnet run samples\run.cs -- alpine -- uname -a           # an image's main process, like docker run; Ctrl+C stops it
dotnet run samples\serve.cs -- .\site                     # nginx serving a folder (read-only share) on http://127.0.0.1:8080/
dotnet run samples\http-client.cs                         # HttpClient with nginx in a VM without a network, through ConnectAsync
dotnet run samples\redis.cs                               # redis:alpine as a throwaway dependency, used with StackExchange.Redis
dotnet run samples\script.cs -- samples\scripts\word-count.py   # a Python script with no network, writing to .\out
dotnet run samples\host-commands.cs                       # a script with no network that runs functions of the app (HostCommands); asks two questions
dotnet run samples\convert.cs -- README.md README.docx     # a document converted with pandoc, through WriteFileAsync and ReadFileAsync
dotnet publish samples\redis.cs -o artifacts\samples\redis      # any sample as a Native AOT app (MSVC linker and vswhere on PATH, as for AotSmoke)
# The library has no environment variables of its own; only tests do.
dotnet test --project tests\MicroVM.UnitTests --filter-trait Category=Docker  # flattening vs `docker export`, and fsck.erofs and e2fsck on our disk images (needs Docker for Linux)

# CI: pushes and pull requests run the unit (Windows, Ubuntu and macOS; with an AOT publish, and builds of the samples, test tools, build.cs and upstream.cs) and agent jobs (a few minutes); changes to only *.md, docs/ or LICENSE run nothing. VM tests never run by themselves: run them on the hosts by hand, or start the workflow:
gh workflow run ci --ref main           # also runs the VM jobs: vm on the hosted Windows runner (~15 min), vm-kvm on Ubuntu (KVM); both run the AOT smoke test
```

## Environment

- Host code, tests and openvmm run on Windows, Linux and macOS. The kernel, the agent and the Linux `openvmm` are built in a Linux VM made with the released package. Only some tests use Docker.
- Keep the kernel source on a Linux file system, not under `/mnt/c`.
- Scripts run on Windows must work in PowerShell. Files copied into the guest or run in a VM need LF line endings: set this in `.gitattributes`.

## Debugging a VM that won't boot

1. Read the console tail and OpenVMM's stderr first.
2. OpenVMM fails at once: check that `HypervisorPlatform` is on and that Windows was restarted afterwards (Linux: access to `/dev/kvm`; macOS: `sysctl kern.hv_support` is 1, and `codesign -d --entitlements - openvmm` shows `com.apple.security.hypervisor`).
3. No console output: check `console=ttyS0`, and that the kernel is an uncompressed `vmlinux` (arm64: `console=ttyAMA0`, and a flat `Image`).
4. Devices missing in the guest: check that the PCIe root complex and a root port for each device are declared.
5. Boot loop: check that `guest_power_actions.reset` is `HALT`.
6. vsock connects but nothing answers: check that the kernel has only the virtio vsock driver active.
7. Socket errors: check the socket path length, 107 bytes at most (103 on macOS).
8. "No image disk" or a mount error for `/lower` or the overlay: the agent didn't find virtio-blk serial `microvm-rootfs`, or the EROFS image is bad. Check the image with `fsck.erofs` (the Docker tests run it), or boot it from the initramfs to compare (`WithInitramfsImage` in `src/MicroVM.Debug`, as `ErofsTests` does).
9. The agent doesn't start at all: `ShellVm` in `src/MicroVM.Debug` boots to the image's shell on the serial console, as `BootTests` does.
