# Security

MicroVM.NET assumes that **you trust the image and the code that runs in the VM**. The VM contains mistakes: a script
that deletes `/` or fills memory hurts only the guest. It isn't built to stop an attacker, so don't use it to run
untrusted code.

Found a vulnerability? [SECURITY.md](../SECURITY.md) says how to report it privately.

## What the host enforces

These hold even against root in the guest:

- **Network access.** `NetworkOptions.Access` and `Rules` are checked in the VMM's network stack, on the host.
- **Link-local addresses.** The guest can't reach `169.254.0.0/16` unless a rule for that range allows it. On a cloud
  machine, `169.254.169.254` gives out the machine's credentials.
- **Read-only shares.** The host refuses writes, even if the guest remounts the folder as writable.
- **Host commands.** The guest can run only the functions in `HostCommands`, at most 64 at a time. Every user in the
  guest can run them, not only root.

Other users in the guest can't control the guest agent: it takes requests only from the host. Root can, because it can
change the agent's memory, but the host still enforces everything in this list.

And for data that comes from outside:

- Downloaded layers and configs are checked against their SHA-256 digest before they are used. An image named by tag is
  whatever the registry says that tag is; name it by digest to pin it.
- The size of manifests and configs, the number of layers and the total uncompressed size (20 GiB) are capped.
- Malformed layers and agent messages fail with an error. Text from the guest is never used as a host path.
- What a guest can make your app hold in memory is capped: 16 MiB for each output of `ExecAsync`, and 64 MiB or your
  `maxBytes` for `ReadFileAsync`. What you read through a stream has no cap.
- Environment values are never logged.

## What isn't protected

### The VMM process

Treat your app and `openvmm` as one program: they run with the same rights, and you decide what those are. A guest that
broke out of the VM could do whatever your app can. The layer parser and the agent protocol haven't been fuzzed, and
there has been no outside security review.

To limit the damage, limit the app:

- Don't run it as administrator or root. The library doesn't need it.
- Run it under an account of its own that can open only the files the app needs. Anything the app can read, such as its
  secrets, is still within reach of `openvmm`. Of your app's environment variables it is given only the few it needs and
  some for debugging, but a process with your rights can look up the rest.
- If the app holds secrets or other people's data, run the VMs from a small service of their own, under another account,
  and keep the secrets out of it. An app can't have fewer rights than its own work needs.
- The account that runs the VMs needs a local data folder it can write to, for the VM's sockets and the image cache
  (unless `ImageCacheDirectory` puts that elsewhere), and on Linux access to `/dev/kvm`. Shared folders are opened with
  its rights too.
- `openvmm` can also write to the image cache, and cached images aren't checked again. So a guest that broke out could
  change what later VMs run. Apps with an `ImageCacheDirectory` of their own don't share a cache, but one that runs as you
  can still reach the others.

### Network

- With the default, `Public`, the guest can send anything to the internet, and it leaves from your machine.
- With `Local` or `Full` it can reach your LAN and every service on your machine's `127.0.0.1`, including ones that
  expect only local programs.
- "LAN" means private address ranges and the networks this machine is directly connected to. A company network with
  public addresses behind another router counts as internet.
- Some clouds also serve credentials or machine settings at other addresses, such as Azure's `168.63.129.16`, which
  `Public` allows. The [guide](guide.md#on-a-cloud-machine) lists the rules that deny them.
- DNS lookups go through the host's resolver, with `Local` too, and a lookup can carry data out. `None` turns DNS off.
- For a guest that should reach nothing, use `Access = NetworkAccess.None`, or `Network = null` for no network device
  at all.

### Shared folders

- The guest reads and writes shares with your account's rights. Linux permissions inside the guest don't limit that.
- On a Linux or macOS host, the guest can create a symlink in a share that points anywhere on the host, and host
  programs will follow it. Don't let them trust links in a folder the guest can write to, as with `docker run -v`.
- The guest can't create device files in a share, except character device 0:0 on Windows and Linux hosts, which has no
  device behind it. Don't share a folder that already contains device files, such as `/dev`: a hostile guest can make
  `openvmm` open the host's device for a moment, with your account's rights.
- Tests that tried to leave a share through symlinks, junctions and `..` found nothing reachable outside it. They used
  Linux's own file-sharing client, and also hand-made and random requests sent straight to the share server.

### Resources

Beyond the CPU count, memory and temporary disk size you set, there are no limits. A guest can keep its CPUs busy, use
all your network bandwidth and fill the disk behind a writable share. Files it writes elsewhere stay in its own memory
or, with a `TempDisk`, in a file on your drive. That file can grow to the size you set and is not encrypted. Other users
can't open it, except administrators. Deleting it doesn't overwrite the data.

### Text from the guest

Process output and `VmFailedException.ConsoleTail` are the guest's own text. They can hold terminal escape sequences or
forged log lines. Use `CleanConsoleTail`, and pass process output through `GuestText.Clean`, before writing it to a
terminal or a log.

### Other programs on your machine

Anyone who can open a VM's sockets can run commands as root in it. The sockets are in a private folder that only your
account can open (on Windows, administrators and the system can too), so this means programs running as you.

### Image names

The registry in an image name decides which server your app contacts. If names come from users, check them against the
registries you allow.

### Registry logins

- `RegistryCredentials` are sent only for images in the registry they name, when it asks: to that registry, or to the
  token server it names. They go over HTTPS, except to a registry or token server on this machine.
- They are kept in your app's memory until it ends. They are never written to disk, logged or given to the guest.
- The image cache doesn't remember who pulled an image. Any program running as you can start a cached private image
  without a login.
