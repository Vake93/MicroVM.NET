# VM test runs

VM tests (`Category=Vm`) need a hypervisor: Windows Hypervisor Platform, KVM or Hypervisor.framework. CI's `vm` and `vm-kvm` jobs run them on hosted runners when started by hand; Linux arm64 runs are by hand on a Raspberry Pi 5, and macOS runs on an Apple silicon Mac (SPEC section 14). Local runs are recorded here. A skipped test is never counted as a pass.

Later full runs replace earlier ones. Milestone-by-milestone history from 2026-12-21 to 2026-12-30 is dropped. Current runtime unless noted: openvmm `ef9ac005` + patch set `p6999ed9c`, kernel 6.18.71-2, agent protocol 12.

## Still-cited earlier results

- **HypervisorPlatform off** (2026-12-21). The owner accepted unit tests as proof. `WindowsHostChecksTests` checks the messages. Gathering the facts on a real machine was tested only with the feature on.
- **M6 on another machine** (2026-12-22). The owner ran a new console project with only `dotnet add package` on a second Windows 11 x64 machine, Windows 11 26H2, `HypervisorPlatform` on: **passed**.
- **M6 clean-machine check** (2026-12-22). Windows Sandbox is not available on Home. A new project, empty NuGet cache and a new standard-user profile worked. A freshly installed Windows 11 with nothing else on it was not tested.
- **Nested virtualization** was tested on AMD only (Windows, and WSL three levels deep).
- **Share escape tests** (2026-12-22): nothing outside the share was reachable. See `docs/decisions.md`, "M4 file shares".
- **`localhost` vs `127.0.0.1`** (2026-12-31, Windows, no VM): a new `HttpClient` connection took 2.0 s to `localhost` and about 1 ms to `127.0.0.1`.

## Known limits that later runs still show

- Raspberry Pi 5 SD-card ext4 has no `huge_file`. `E2fsckFindsNoErrors` fails there; it makes files of 2 TiB and more.
- Docker tests skip when Docker is not running, or from an SSH session on Windows where the credential helper has no logon session.
- CI's VM jobs have not been recorded as run in the latest entries.

## 2026-12-31: last recorded exFAT share runs

2027-01-01 did not run the exFAT share tests. Last recorded passes:

- Windows 11 Home build 26300, x64, patch 0018, exFAT at `R:\t`: VM tests **205 passed, 0 failed, 6 skipped**; `NonNtfsShareTests` **9 passed**.
- MacBook Air (Apple M1), macOS 27.3.1, patch 0018, exFAT: VM tests **212 passed, 0 failed, 8 skipped**.
- Raspberry Pi 5, Debian 13, patch 0018, exFAT: VM tests **213 passed, 0 failed, 7 skipped**.
- WSL2 Ubuntu 26.04 on KVM, exFAT, 2026-12-30: VM tests **201 passed, 0 failed, 7 skipped**.

## 2027-01-01: chaos tests, and the two bugs they came with

Runtime: openvmm `ef9ac005` + patch set `p6999ed9c`, kernel 6.18.71-2, agent protocol 12.

- Windows 11 Home build 26300, x64: unit tests **566 passed, 0 failed, 20 skipped**; VM tests **209 passed, 0 failed, 16 skipped**. Afterwards one failure message in `ChaosTests` changed; it and `ConnectTests` ran again: **21 passed**. The AOT smoke test passed.
- WSL2 Ubuntu 26.04 on KVM: unit tests **561 passed, 0 failed, 25 skipped**; VM tests **208 passed, 0 failed, 17 skipped**.
- Longer chaos runs, 40 s for each case, all passed: `ChaosTests` on Windows with seeds 2, 5 and 6 (232,000 calls) and on KVM with seeds 2 and 5 (149,000 calls), `ConnectChaosTests` in WSL with seeds 2 and 5 (214,000 calls).
- Raspberry Pi 5, Debian 13, the tests that need Docker included: unit tests **567 passed, 2 failed, 17 skipped**; VM tests **208 passed, 0 failed, 17 skipped**. The two failures are the SD-card `huge_file` limit above.
- After those runs, a review made the chaos tests stricter and fixed a false report of leaked processes. The chaos tests then passed again with seeds 2 and 5: `ChaosTests` on Windows, 20 s for each case (67,000 calls), and on the Pi, 30 s (57,000 calls), and `ConnectChaosTests` on the Pi, 30 s (81,000 calls). The unit tests passed again on Windows with the same counts.
- MacBook Air (Apple M1), macOS 27.3.1, with the stricter chaos tests: unit tests **562 passed, 0 failed, 24 skipped**; VM tests **207 passed, 0 failed, 18 skipped**. `ChaosTests` passed with seeds 2 and 5, 30 s for each case (173,000 calls).
- With the old agent, `AServerThatDiesDuringAnUploadNeverLooksLikeANormalEnd` failed on Windows in each of three runs, and so did three of the four cases of `ChaosTests`. `HelperCallTests` failed before its fix.
- `WhatAServerSendsWhileTheVmStopsArrives(msBetweenReads: 10)` passed in these runs, but failed now and then on Windows: 2 of 6 runs alone, 3 of 4 on a busy machine. Fixed on 2027-01-02.
- Not run: the exFAT share tests, the VM tests that need Docker on hosts other than the Pi, and CI's VM jobs. CI's other jobs passed.

## 2027-01-02: fixes from a review of the code

Same runtime. Branch `review-fixes`.

- Windows 11 Home build 26300, x64, all the changes: unit tests **605 passed, 0 failed, 20 skipped**; VM tests, in two processes at once, **213 passed, 0 failed, 16 skipped**. In the run before, `FinishedCallsLeaveNoPipesOpenInTheAgent` failed: it counted pipes that the test before it was still closing. It now looks for growth. Before the last change, to the output of processes during a stop, `ChaosTests` passed with seeds 2 and 5, `ConnectChaosTests` in a Linux VM, 15 s for each case, and the AOT smoke test. `ChaosTests` passed again after it with seed 2, 10 s.
- MacBook Air (Apple silicon), macOS 27.3.1:
  - `8ea95f1`, all but the last change: VM tests **208 passed, 1 failed, 18 skipped**. `TheEndOfRedirectedInputReachesTheGuest` hung, see below.
  - `3ecb389`, all the changes: unit tests **601 passed, 0 failed, 24 skipped**. `ChaosTests` passed with seeds 2 and 5, 30 s for each case.
  - `1729377`, which adds the fix of the test below: VM tests **211 passed, 0 failed, 18 skipped**.
- `TheEndOfRedirectedInputReachesTheGuest` hung twice on the Mac, and on Windows in 4 of 164 runs, four at once. The VM had stopped and the app had exited: the test's own helper missed the exit. It cancelled one `Process.WaitForExitAsync` while it started another, and .NET's `Process.Exited` isn't thread-safe. The helper now waits once for each process: 424 of 424 such runs passed on Windows, and 620 of 620 on the Mac, three at once.
- The failure of `WhatAServerSendsWhileTheVmStopsArrives(msBetweenReads: 10)` didn't come back in 11 runs of the branch and 6 of `main`. With a read every 47 ms, output was lost in 2 of 10 stops, and with one every 78 ms in all 10. The test now reads during the stop or only after it. Without the fix the second case fails.
- Raspberry Pi 5, Debian 13, `1729377`, the tests that need Docker included: unit tests **607 passed, 1 failed, 17 skipped**; VM tests, in two processes at once, **212 passed, 0 failed, 17 skipped**. The failure is `E2fsckFindsNoErrors`, the SD-card `huge_file` limit above. `ChaosTests` and `ConnectChaosTests` passed with seeds 2 and 5, 30 s for each case.
- Not run: Linux x64, the exFAT share tests, the tests that need Docker on hosts other than the Pi, and CI's VM jobs.
