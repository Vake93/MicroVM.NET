# Contributing

Thanks for your interest. This project is developed by its owner, and **pull requests are not accepted**: the
repository only takes pull requests from collaborators.

You are welcome to:

- **Fork it.** The code is MIT licensed (`LICENSE`), so you can change and redistribute your fork under those terms.
  The guest kernel, which the build downloads into `kernel/prebuilt/`, is GPL-2.0; see `THIRD-PARTY-NOTICES.md`.
- **Report bugs or ask questions** in the issue tracker. Include:
  - your host: the Windows build (`winver`), the Linux distribution, kernel and CPU type (`uname -srm`), or the macOS
    version and Mac model (`sw_vers`, `sysctl -n hw.model`), and whether it is itself a VM (WSL2, a cloud machine)
  - the MicroVM.NET version and the image
  - what you ran, and the output. For a VM that fails to start, include `VmFailedException.CleanConsoleTail`
