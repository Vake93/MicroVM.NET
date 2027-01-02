# MicroVM.NET.Runtime.osx-arm64

Native files for [MicroVM.NET](https://github.com/Vake93/MicroVM.NET) on macOS 13 or later with Apple silicon. The
`MicroVM.NET` package depends on this one, so don't add it yourself.

| File (`runtimes/osx-arm64/native/`) | What | Licence |
|---|---|---|
| `openvmm` | [OpenVMM](https://github.com/microsoft/openvmm), the VMM, built from a pinned commit with our patches and signed (ad hoc) with the hypervisor entitlement that Hypervisor.framework requires | MIT |
| `Image` | Linux guest kernel (flat arm64 image, 4K pages), unmodified upstream source with our configuration | GPL-2.0-only |
| `init` | The guest agent (PID 1 in the VM), Native AOT, static musl | MIT |

Depending on how the package is restored or copied, `openvmm` can arrive without execute permission. MicroVM.NET adds
it the first time it starts a VM; if it can't, for example in a read-only folder, the error says which file to `chmod +x`. Don't
re-sign or strip `openvmm`: without its entitlement, macOS refuses it the hypervisor.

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
