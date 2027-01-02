# MicroVM.NET.Runtime.win-x64

Native files for [MicroVM.NET](https://github.com/Vake93/MicroVM.NET) on Windows x64. The `MicroVM.NET` package
depends on this one, so don't add it yourself.

| File (`runtimes/win-x64/native/`) | What | Licence |
|---|---|---|
| `openvmm.exe` | [OpenVMM](https://github.com/microsoft/openvmm), the VMM, built from a pinned commit with our patches | MIT |
| `vmlinux` | Linux guest kernel, unmodified upstream source with our configuration | GPL-2.0-only |
| `init` | The guest agent (PID 1 in the VM), Native AOT, static musl | MIT |

`VERSIONS.txt` names the OpenVMM commit and patch set, the kernel version and the SHA-256 of all three files.

## Licences

The package licence is `MIT AND GPL-2.0-only` because it contains the Linux kernel. The kernel runs inside the VM
as a separate program and does not link with the MIT-licensed code. `licenses/` holds:

- `kernel-GPL-2.0.txt`: the kernel's licence
- `kernel-config`: the exact configuration the kernel was built with
- `kernel-SOURCE`: the upstream source tarball (URL and SHA-256)
- `kernel-SOURCE-OFFER.txt`: the written offer for the kernel source
- `openvmm-LICENSE`, `openvmm-PATCHES.txt`: OpenVMM's licence, and the SHA-256 of each patch applied to it (the patches are in `third_party/openvmm/patches/` in the repository)
- `LICENSE`: MIT, for this project's own code
- `THIRD-PARTY-NOTICES.md`: every third-party component and its licence
