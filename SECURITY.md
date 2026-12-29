# Security policy

MicroVM.NET is a preview, and it is for code you trust. [docs/security.md](docs/security.md) says what it protects and
what it doesn't.

## Reporting a vulnerability

**Please don't open a public issue.** Report it privately on GitHub: open this repository's **Security** tab and choose
**Report a vulnerability**. Only you and the maintainers can see the report.

Please include:

- the package version or commit, your operating system, and whether the machine is x64 or arm64
- what an attacker could do, and what they need first
- steps or a small program that shows it

## Supported versions

Fixes go into the latest version only.

## What counts

Report anything that breaks a promise in [docs/security.md](docs/security.md), for example:

- the guest reaches a host file outside its shared folders, or changes a read-only one
- the guest connects to something its `NetworkAccess` or network rules refuse
- a program in the guest that isn't root, or another user on the host, controls the guest agent
- an image or a guest message runs code on the host, or writes a file where it shouldn't
- a download with the wrong digest is accepted

A guest that breaks out of the VM counts too, although we don't promise to stop an attacker yet.

## What doesn't

- Anything you gave the guest: a writable share, a forwarded port, or the network its `NetworkAccess` and rules allow.
- Limits that [docs/security.md](docs/security.md) already describes, such as a guest that uses all your bandwidth.
- Programs running as you on the host. They can already do everything you can.

Bugs in OpenVMM or the Linux kernel themselves are best reported to
[OpenVMM](https://github.com/microsoft/openvmm/security/policy) or the
[kernel's security team](https://docs.kernel.org/process/security-bugs.html). Tell us too if our packages need an update.
