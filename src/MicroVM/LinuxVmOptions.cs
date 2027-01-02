namespace MicroVM;

public sealed record LinuxVmOptions
{
    /// <summary>What the kernel and the agent need.</summary>
    internal const int MinMemoryMb = 128;

    public required ImageRef Image { get; init; }

    /// <summary>When a tag is looked up in its registry. No effect on archives and on images named by digest.</summary>
    public PullPolicy Pull { get; init; } = PullPolicy.IfMissing;

    /// <summary>For private images. null = pull anonymously. Not used for archives, nor for a cached image unless <see cref="Pull"/> asks the registry.</summary>
    public RegistryCredentials? RegistryCredentials { get; init; }

    /// <summary>
    /// The folder for downloaded and converted images. Give it one of its own. If it is missing it is created, closed to
    /// other users; one that exists keeps its permissions. Nothing is ever deleted from it: to free the space, delete the
    /// whole folder while no VM uses it. null = a folder in the user's local data folder, which every app of this user
    /// shares.
    /// </summary>
    /// <remarks>
    /// Whoever can write to the folder decides what runs in the VMs, because cached images aren't checked again.
    /// </remarks>
    public string? ImageCacheDirectory { get; init; }

    /// <summary>
    /// Virtual CPUs: at most 64, or 512 on arm64, the most the guest's kernel can use. It may be more than the host has.
    /// </summary>
    public int Cpus { get; init; } = 1;

    /// <summary>
    /// The guest's memory: at least 128, at most what the host has. Files it writes outside shares are kept in it too,
    /// unless there is a <see cref="TempDisk"/>.
    /// </summary>
    public int MemoryMb { get; init; } = 512;

    /// <summary>
    /// The main process's arguments, like those after the image in <c>docker run</c>: they replace the image's Cmd and go
    /// to its Entrypoint, or are the whole command if there is none. null = the image's Cmd. Empty = none.
    /// </summary>
    public IReadOnlyList<string>? Command { get; init; }

    /// <summary>
    /// Replaces the image's Entrypoint, like <c>docker run --entrypoint</c>. The image's Cmd is then not used either: give
    /// a <see cref="Command"/> if you need one. null = the image's. Empty = none, so that <see cref="Command"/> runs as it
    /// is.
    /// </summary>
    public IReadOnlyList<string>? Entrypoint { get; init; }

    /// <summary>
    /// false = boot the VM without running the image's own process, to run only commands in it. Can't be combined with a
    /// <see cref="Command"/> or an <see cref="Entrypoint"/>.
    /// </summary>
    public bool StartMainProcess { get; init; } = true;
    public IDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>();
    public string? WorkingDirectory { get; init; }

    public string? User { get; init; }

    /// <summary>null = no network device.</summary>
    public NetworkOptions? Network { get; init; } = new();

    public IList<Share> Shares { get; init; } = [];

    /// <summary>
    /// Functions of this app that programs in the guest can run as commands, for example a script that looks up a price or
    /// saves a result. They need no network. See <see cref="HostCommandCollection"/>.
    /// </summary>
    public HostCommandCollection HostCommands { get; init; } = [];

    /// <summary>
    /// A disk for the files the guest writes to <c>/</c> and <c>/tmp</c>, for when they don't fit in its memory. null =
    /// keep them in memory. Disposing the VM doesn't dispose the disk.
    /// </summary>
    public TempDisk? TempDisk { get; init; }

    /// <summary>
    /// Exposes hardware virtualization (Intel VT-x or AMD-V) to the guest, so code in it can run its own VMs through
    /// <c>/dev/kvm</c>. x64 hosts only: <c>LinuxVm.StartAsync</c> throws <see cref="HostNotSupportedException"/>
    /// where <see cref="HostCapabilities.NestedVirtualization"/> is false. The inner VMs' memory comes out of
    /// <see cref="MemoryMb"/>, so raise it. Off by default: the guest's device I/O is a little slower with it on.
    /// </summary>
    public bool NestedVirtualization { get; init; }

    /// <summary>From boot until the main process has started. Excludes pulling and converting the image.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The folder that holds <c>openvmm</c> (<c>openvmm.exe</c> on Windows), the kernel (<c>vmlinux</c>;
    /// <c>Image</c> on arm64) and <c>init</c>. null = where the runtime package puts them: <c>runtimes/&lt;rid&gt;/native</c>
    /// next to the app, or the app folder itself.
    /// </summary>
    public string? RuntimeDirectory { get; init; }

    /// <summary>
    /// For debugging: extra Linux kernel command-line arguments, one per item, added after the library's own. For
    /// example <c>loglevel=7</c> shows the kernel's boot messages in <see cref="VmFailedException.ConsoleTail"/>.
    /// </summary>
    public IReadOnlyList<string> KernelArguments { get; init; } = [];

    /// <summary>For MicroVM.Debug: another way for the image to reach the guest. null = an EROFS disk.</summary>
    internal PrepareRootfs? PrepareRootfs { get; init; }

    /// <summary>CONFIG_NR_CPUS of our kernels. A guest with more CPUs starts, but silently leaves out the rest.</summary>
    internal static int MaxCpus(bool arm64) => arm64 ? 512 : 64;

    /// <summary>
    /// Checks the values that need no host or image; every start calls it first, before any download. Host-dependent
    /// checks happen in NetworkPlan and SharePlan.
    /// </summary>
    internal void Validate()
    {
        ValidateMachine();
        ValidateMainProcess();
        Network?.Validate();
        if (Shares is null)
            throw new ArgumentNullException(nameof(Shares));
        if (HostCommands is null)
            throw new ArgumentNullException(nameof(HostCommands));
        HashSet<string> guestPaths = new(StringComparer.Ordinal);
        for (int i = 0; i < Shares.Count; i++)
        {
            Share share = Shares[i]
                ?? throw new ArgumentException($"Shares[{i}] is null.", nameof(Shares));
            string guestPath = Share.NormalizeGuestPath(share.GuestPath, i);
            if (!guestPaths.Add(guestPath))
                throw new ArgumentException(
                    $"Shares[{i}]: guest path {guestPath} is used by more than one share.",
                    nameof(Shares)
                );
            // A share at /run would get a folder for the commands in the caller's own folder, or fail if it is read-only.
            if (HostCommands.Count > 0 && Overlap(guestPath, Agent.AgentProtocol.HostCommandFolder))
                throw new ArgumentException(
                    $"Shares[{i}]: guest path {guestPath} can't be used with host commands, which need {Agent.AgentProtocol.HostCommandFolder}.",
                    nameof(Shares)
                );
        }
        ExecRequests.Validate(this);
    }

    /// <summary>
    /// A copy with collections of its own, for a VM to keep: the app may change these for its next VM. Only for options
    /// that passed <see cref="Validate"/>.
    /// </summary>
    internal LinuxVmOptions Copy() =>
        this with
        {
            Command = Command?.ToArray(),
            Entrypoint = Entrypoint?.ToArray(),
            Environment = new Dictionary<string, string>(
                Environment ?? new Dictionary<string, string>()
            ),
            Network = Network is null
                ? null
                : Network with
                {
                    Ports = [.. Network.Ports],
                    Rules = [.. Network.Rules],
                },
            Shares = [.. Shares],
            HostCommands = HostCommands.Copy(),
            KernelArguments = [.. KernelArguments],
        };

    /// <summary>One of the two folders is the other one or inside it.</summary>
    private static bool Overlap(string a, string b) =>
        (a + "/").StartsWith(b + "/", StringComparison.Ordinal)
        || (b + "/").StartsWith(a + "/", StringComparison.Ordinal);

    /// <summary>What can be known without the image, whose Entrypoint may come before <see cref="Command"/>.</summary>
    private void ValidateMainProcess()
    {
        if (!StartMainProcess && (Command is not null || Entrypoint is not null))
            throw new ArgumentException(
                "StartMainProcess is false, so there can't be a Command or an Entrypoint.",
                nameof(StartMainProcess)
            );
        if (Entrypoint is [null or "", ..])
            throw new ArgumentException(
                "Entrypoint's first element can't be empty. An empty list removes the image's entrypoint.",
                nameof(Entrypoint)
            );
        if (Entrypoint is [] && Command is null or [] or [null or "", ..])
            throw new ArgumentException(
                "Without an entrypoint, Command must have at least one element, and the first can't be empty.",
                nameof(Command)
            );
    }

    private void ValidateMachine()
    {
        if (!Enum.IsDefined(Pull))
            throw new ArgumentException($"Unknown pull policy {Pull}.");
        if (Image is null)
            throw new ArgumentNullException(nameof(Image), "An image is required.");
        RegistryCredentials?.Validate();
        if (Cpus < 1)
            throw new ArgumentOutOfRangeException(
                nameof(Cpus),
                Cpus,
                "At least one CPU is needed."
            );
        int maxCpus = MaxCpus(RuntimeAssets.IsArm64);
        if (Cpus > maxCpus)
            throw new ArgumentOutOfRangeException(
                nameof(Cpus),
                Cpus,
                $"The guest's kernel can use at most {maxCpus} CPUs."
            );
        if (MemoryMb < MinMemoryMb)
            throw new ArgumentOutOfRangeException(
                nameof(MemoryMb),
                MemoryMb,
                $"At least {MinMemoryMb} MB of memory is needed."
            );
        if (StartTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(StartTimeout),
                StartTimeout,
                "StartTimeout must be positive."
            );
        if (KernelArguments is null)
            throw new ArgumentNullException(nameof(KernelArguments));
        // The kernel splits its command line on spaces, so an argument with whitespace in it would become several.
        foreach (string arg in KernelArguments)
            if (
                string.IsNullOrEmpty(arg) || arg.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            )
                throw new ArgumentException(
                    $"Kernel argument '{arg}' is empty or has whitespace in it. Give one argument per item, such as \"loglevel=7\".",
                    nameof(KernelArguments)
                );
    }
}
