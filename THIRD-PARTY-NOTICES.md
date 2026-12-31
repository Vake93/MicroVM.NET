# Third-party notices

This repository's own code is under the MIT License (`LICENSE`). It also contains, or builds into its outputs, the
third-party components below, each under its own licence.

## Prebuilt binaries

The files are assets of this repository's [GitHub releases](https://github.com/Vake93/MicroVM.NET/releases), named
`openvmm-<commit>-<patch set>` and `kernel-<version>-<build>`. The folders below have their hashes, and the build
downloads the files into them. Commits up to 2026-12-31 have the files themselves.

| Component | Where | Licence | Source |
|---|---|---|---|
| OpenVMM (`openvmm.exe` for Windows x64, `openvmm` for Linux x64 and arm64 and for macOS arm64), built from the pinned commit with our patches | `third_party/openvmm/prebuilt/` | MIT, `third_party/openvmm/LICENSE` | https://github.com/microsoft/openvmm at the commit in `third_party/openvmm/VERSION`, plus `third_party/openvmm/patches/`; rebuilt by `build/build.cs` (for Linux, with `third_party/openvmm/build-linux.sh`) |
| Linux kernel (`vmlinux` for x64, `Image` for arm64) | `kernel/prebuilt/` | **GPL-2.0** (with the Linux syscall note), `kernel/prebuilt/GPL-2.0.txt` | See below |

OpenVMM links many Rust crates, mostly under MIT or Apache-2.0; their list is in OpenVMM's `Cargo.lock` at the
pinned commit.

`third_party/openvmm/vmservice.proto`, OpenVMM's API definition with our patches' additions, is under the same licence.
The library's client code is generated from it.

### Linux kernel

The guest kernel is the only part of this repository that is not under a permissive licence. It is unmodified
upstream Linux, built with our configuration:

- Source: the upstream tarball named in `kernel/VERSION` (URL and SHA-256), also recorded in each build's `SOURCE`
  file under `kernel/prebuilt/<version>-<build>/<arch>/`.
- Configuration: that folder's `config`, produced from the fragments in `kernel/config/`.
- Build scripts and the files they read: `build/build.cs`, and everything in `kernel/` except `kernel/prebuilt/`.

Together these are the complete corresponding source for each prebuilt kernel. The kernel runs inside the VM as
a separate program; the MIT-licensed code here does not link with it.

The `MicroVM.NET.Runtime.<rid>` NuGet packages ship the kernel, so each carries, under `licenses/`, the GPL-2.0
text, the build's `config` and `SOURCE`, and the written offer for the source (`kernel/SOURCE-OFFER.txt`). Their
licence expression is `MIT AND GPL-2.0-only`. The `MicroVM.NET` package holds only MIT-licensed code.

## Built into the guest agent

The agent (`src/MicroVM.Agent`, published as a static `init` binary) statically links:

| Component | Licence |
|---|---|
| .NET runtime (Native AOT) | MIT |
| musl libc | MIT |

## NuGet packages

Versions are pinned in `Directory.Packages.props`.

| Package | Licence | Used by |
|---|---|---|
| Google.Protobuf | BSD-3-Clause | library (OpenVMM's API) |
| Grpc.Core.Api, Grpc.Net.Client | Apache-2.0 | library (OpenVMM's API) |
| Grpc.Tools | Apache-2.0 | build only |
| ZstdSharp.Port | MIT | library |
| Microsoft.CodeAnalysis.CSharp | MIT | build only (repository analyzer) |
| xunit.v3 | Apache-2.0 | tests only |
| Microsoft.Extensions.TimeProvider.Testing | MIT | tests only |
| Microsoft.Diagnostics.Tracing.TraceEvent | MIT | profiling tool only (`tests/Tools/alloc-report.cs`) |
| Cake.Sdk (version in `build/build.cs`) | MIT | build only |
| StackExchange.Redis (version in `samples/redis.cs`) | MIT | sample only |

Local .NET tools (`dotnet-tools.json`, not shipped): CSharpier, dotnet-trace, dotnet-counters and dotnet-gcdump, all MIT.
