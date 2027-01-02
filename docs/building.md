# Building from source

For people who want to build, change or debug MicroVM.NET itself. [How it works](how-it-works.md) explains the parts,
and [AGENTS.md](../AGENTS.md) has the full list of commands, including profiling and test volumes.

## What is built from what

| Part | Built by | In the repository? |
|---|---|---|
| The library | `dotnet build` | |
| Guest agent (`init`) | target `Agent` | No: every clone builds it |
| `openvmm` | target `OpenVmm` | Its hash. The files for all four runtimes are in a [GitHub release](https://github.com/Vake93/MicroVM.NET/releases) |
| Guest kernel | target `Kernel` | Its hash and configuration. The files for x64 and arm64 are in a GitHub release |

The targets are in [build/build.cs](../build/build.cs), a [Cake](https://cakebuild.net) app in one file, which needs only
the .NET SDK: `dotnet run build/build.cs -- --target=Agent`. Its header lists all targets and options.

Target `Stage` collects the last three into `artifacts/runtime/<rid>`, where samples and tests find them. It
downloads `openvmm` and the kernel the first time (about 45 to 60 MB, no GitHub account needed), into the `prebuilt`
folders of `third_party/openvmm` and `kernel`, and checks them against the hashes in git.

The agent, the kernel and the Linux `openvmm` are built on Linux, on every host in a VM that
[build/LinuxBuild](../build/LinuxBuild) makes. It uses the released `MicroVM.NET` package from nuget.org, not the source
next to it, so these builds work in a new clone, and while the library or the agent is half changed. Its version is in
`Directory.Packages.props`. You don't need Docker. The first build downloads the package with the runtimes of all four
hosts, about 90 MB (300 MB unpacked).

## First build on Windows

You need the .NET SDK named in [global.json](../global.json) and the Windows Hypervisor Platform (see the
[README](../README.md#requirements)).

```powershell
dotnet build
dotnet run samples\shell.cs -- alpine
```

On Windows, building a sample, the VM tests or the AOT smoke test also builds the agent, when its source has changed,
and stages the runtime.

## First build on Linux

You need the .NET SDK and access to `/dev/kvm`. The runtime isn't staged automatically:

```sh
dotnet run build/build.cs -- --target=Agent    # on arm64: --target=Agent --rid=linux-musl-arm64
dotnet run build/build.cs -- --target=Stage
dotnet run samples/shell.cs -- alpine
```

The arm64 agent is cross-compiled on x64 hosts with `--rid=linux-musl-arm64`, or built natively on an arm64 host, which
builds only that one. The build's VM gets 4 GB of memory. On a host with no more than that, such as a small Raspberry
Pi, add `--memory=2048`, which is enough for the agent.

## First build on macOS

You need a Mac with Apple silicon and the .NET SDK. The runtime isn't staged automatically:

```sh
dotnet run build/build.cs -- --target=Agent --rid=linux-musl-arm64
dotnet run build/build.cs -- --target=Stage
dotnet run samples/shell.cs -- alpine
```

The `openvmm` for macOS that `Stage` downloads is signed for Hypervisor.framework already, so you need Rust only to
change it.

## Samples

Each is one file. Run it with `dotnet run samples/<name>.cs -- <args>`, or publish it as a Native AOT app with
`dotnet publish samples/<name>.cs`, which needs the platform's C++ linker.

| Sample | Shows |
|---|---|
| `run.cs` | An image's main process and its output, like `docker run` |
| `shell.cs` | A shell in an image, like `docker run -it`, with a temporary disk for what you write |
| `serve.cs` | nginx serving a folder from your machine through a read-only share |
| `http-client.cs` | `HttpClient` with a web server in a VM without a network, through `ConnectAsync` |
| `redis.cs` | Redis as a throwaway dependency for a test |
| `script.cs` | A Python script with no network, a read-only folder and a time limit |
| `host-commands.cs` | A script without a network that gets data, approval and a place for its result from functions of the app |
| `convert.cs` | A document converted with pandoc: one file in, one out, without a shared folder or a network |

They use the library's source. To use one outside the repository, replace its `#:project` line with
`#:package MicroVM.NET@1.*`.

## Tests

```sh
dotnet test --project tests/MicroVM.UnitTests    # no hypervisor needed
dotnet test --project tests/MicroVM.VmTests      # boots real VMs
```

The tests run on Microsoft.Testing.Platform. Add `--filter-class "*ErofsTests"` or `--filter-method "*Name"` to run some of
them; a filter that matches nothing fails the run.

Tests in the `Docker` category compare our output with Docker's and check our EROFS and ext4 disk images. They skip
themselves when Docker isn't running. Every run writes a TRX file with full failure details to
`artifacts/test-results`.

CI (`.github/workflows/ci.yml`) runs the first group on each push and pull request (not for changes to documents alone),
on Windows, Ubuntu and macOS.
The VM tests run on Windows and Ubuntu when the `ci` workflow is started by hand. arm64 VM tests are run by hand on a
Raspberry Pi 5, and macOS ones on a Mac, because GitHub's arm64 macOS runners have no nested virtualization.

## Packages

```powershell
dotnet run build\build.cs -- --target=Agent                          # both agents are needed
dotnet run build\build.cs -- --target=Agent --rid=linux-musl-arm64
dotnet run build\build.cs -- --target=Pack
```

This writes five packages to `artifacts\packages`: `MicroVM.NET`, and a runtime package each for `win-x64`, `linux-x64`,
`linux-arm64` and `osx-arm64`. `MicroVM.NET` depends on all four, so an app built on one host runs on the others.
`dotnet publish -r <rid>` keeps only that host's files. The debug symbols go into a sixth file, `MicroVM.NET.*.snupkg`.

An arm64 host (a Mac or a Raspberry Pi) builds only the arm64 agent: copy `artifacts/agent/linux-musl-x64` from an x64
machine before `Pack`, and run `--publish` on an x64 host.

For packages to publish, add `--publish`:

```powershell
dotnet run build\build.cs -- --target=Pack --publish
```

It stops if there are uncommitted changes or the commit isn't pushed, because packages name the commit they come from, and
if `openvmm` or a kernel isn't in its GitHub release yet (see target `Upload` below). It builds both
agents from that commit, so you don't need to build them first.

At the end it puts the packages in a draft release on GitHub, `v<version>`, which needs the
[GitHub CLI](https://cli.github.com), logged in with write access. Only people with write access see a draft. It then
prints two commands for you to run: one pushes the packages to nuget.org, the other publishes the draft, as GitHub's
"Latest" release unless it is a preview. Edit the draft's notes before that to say what changed. If you pack the same
version again, the draft gets the new packages and keeps your notes. The notes link to [test-runs.md](test-runs.md) in the
release's commit, so commit the latest test results before you build. The link works once the release is published.

The version goes up by itself: it is one patch above the newest release on nuget.org (1.0.1 after 1.0.0). For a new minor
or major version, set `VersionPrefix` in `Directory.Build.props`, which is used when it is higher. For a preview,
`--version-suffix=preview.1` adds a suffix. nuget.org takes a few minutes to list an upload, so wait for that before you
build the next version. Without `--publish`, the version is `VersionPrefix`.

The skill `nuget-publish` in `.claude/skills` does this, and checks the packages: it boots a VM from a new app that uses them.

## Changing openvmm or the kernel

- **openvmm** is a pinned commit plus the patches in `third_party/openvmm/patches`. After changing a patch, run
  target `OpenVmm` on Windows (needs Rust and the MSVC tools), then again with `--rid=linux-x64` and
  `--rid=linux-arm64`, then target `OpenVmm` on a Mac (needs Rust and the Xcode command line tools; it signs `openvmm`
  ad hoc with the hypervisor entitlement), and commit the results. Use Linux ones that an x64 machine built: on an
  arm64 one the bytes differ.
- **Uploading**: git takes only the hashes and build facts of a new `openvmm` or kernel. Commit and push those, then run
  target `Upload` on each machine that built some of them. It needs the [GitHub CLI](https://cli.github.com), logged in
  with write access to the repository, and adds what is missing to the releases `openvmm-<commit>-<patch set>` and
  `kernel-<version>-<build>`. Until then, `Stage` fails for that commit on other machines. Files in a release are never
  replaced, and never delete such a release: older commits need it.
- **OpenVMM's own tests**: target `OpenVmmTest` runs the unit tests of the crates our patches change, on Windows or a
  Mac, or in a VM with `--rid=linux-x64`. If a patch changes another crate, add it to `PatchedCrates` in
  `build/build.cs`. On a Mac it skips the tests in `third_party/openvmm/skipped-tests-macos.txt`, which fail there
  without our patches too; the file says why.
- Both targets reset the checkout in `%LOCALAPPDATA%\microvm\ob` (`~/Library/Caches/microvm/ob` on a Mac) to the pinned
  commit plus the patches. Save your edits to a patch file before you run them.
- **Moving to a newer OpenVMM**: update every line of `third_party/openvmm/VERSION`, rebase the patches, copy the new
  `vmservice.proto`, and read what changed upstream in the parts we use. Then run `OpenVmmTest`, build `openvmm`
  for all four runtimes, and run the full test suites on each host.
- **The kernel** is configured by the fragments in `kernel/config`. Raise `build=` in `kernel/VERSION`, then run target
  `Kernel`, then again with `--arch=aarch64`, commit the results and upload the kernels.
- **Moving to a newer kernel**: target `KernelUpdate` pins the newest release of the same series (or the one `--to`
  names), builds it for x64 and arm64, lists the options that changed and deletes the old build. After a failure, run it
  again: it goes on with what is missing. Then run the full test suites on each host, commit the results and
  upload the kernels. Every build checks the release's signature with the key in `kernel/gregkh.gpg`.
- The skills `openvmm-update` and `kernel-update` in `.claude/skills` do both kinds of update, with a review of what changed
  upstream.
- **When to update**: the workflow `upstream` runs `build/upstream.cs` every day and opens issues labelled `upstream`. It
  reports OpenVMM security advisories, and kernel CVEs that a newer release fixes if they are in code our kernel has,
  rated high or critical, and attackable over the network. On Mondays it also reports newer versions, with the other
  CVEs. Most kernel CVEs aren't rated, so read that list too. To see the report without opening issues, run
  `dotnet run build\upstream.cs -- --summary`.
- `kernel/build.sh` writes `compiled-files.txt` beside each kernel: the source files it was built from, which that check
  needs. Commit it with the kernel's hash.

## The other documents

- [SPEC.md](SPEC.md): the design, its decisions and the milestones
- [decisions.md](decisions.md): a dated log of decisions and findings; later entries replace earlier ones
- [test-runs.md](test-runs.md): recorded VM test runs
