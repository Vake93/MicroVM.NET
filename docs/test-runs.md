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
