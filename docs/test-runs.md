# VM test runs

VM tests (`Category=Vm`) need the Windows Hypervisor Platform, which GitHub-hosted runners don't reliably offer (SPEC section 12). Until a runner with a hypervisor exists, they run locally before each milestone is finished. Each run is recorded here. A skipped test is never counted as a pass.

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
