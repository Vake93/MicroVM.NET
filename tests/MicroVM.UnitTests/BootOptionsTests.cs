using System.Net.Sockets;

namespace MicroVM.UnitTests;

public sealed class BootOptionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "microvm-boot-" + Guid.NewGuid().ToString("N")
    );

    public BootOptionsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void NoExtraArgumentsGiveOurCommandLine() =>
        Assert.Equal(VmBoot.KernelCmdline, VmBoot.BuildCmdline([]));

    [Fact]
    public void ExtraArgumentsFollowOurs() =>
        Assert.Equal(
            VmBoot.KernelCmdline + " microvm.shell loglevel=7",
            VmBoot.BuildCmdline(["microvm.shell", "loglevel=7"])
        );

    [Theory]
    [InlineData("")]
    [InlineData("loglevel=7 debug")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\0b")]
    public void ArgumentsWithWhitespaceOrControlCharactersAreRejected(string arg)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            (Valid with { KernelArguments = ["loglevel=7", arg] }).Validate()
        );
        Assert.Equal(nameof(LinuxVmOptions.KernelArguments), e.ParamName);
    }

    [Fact]
    public void AVmCannotHaveMoreMemoryThanItsHost()
    {
        const long HostBytes = (8192L << 20) + 1000; // rarely a whole number of MB
        VmBoot.CheckHostMemory(8192, HostBytes);
        ArgumentOutOfRangeException e = Assert.Throws<ArgumentOutOfRangeException>(() =>
            VmBoot.CheckHostMemory(8193, HostBytes)
        );
        Assert.Equal(nameof(LinuxVmOptions.MemoryMb), e.ParamName);
        Assert.Contains("8192 MB", e.Message, StringComparison.Ordinal);
    }

    /// <summary>.NET's own figure is the same, unless a container or a setting limits this process.</summary>
    [Fact]
    public void TheHostsMemoryIsRead()
    {
        long bytes = HostPlatforms.Current.TotalMemoryBytes;
        Assert.InRange(bytes, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, 1L << 50);
    }

    public static readonly TheoryData<Exception> FileErrors =
    [
        new IOException("There is not enough space on the disk."),
        new UnauthorizedAccessException("Access to the path is denied."),
    ];

    [Theory]
    [MemberData(nameof(FileErrors))]
    public async Task AFileErrorWhileCreatingTheVmGivesALinuxVmException(Exception error)
    {
        VmSpec spec = new()
        {
            KernelPath = "",
            InitrdPath = "",
            KernelCmdline = "",
        };
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            VmBoot.CreateVmAsync(
                new FailingBackend(error),
                HostPlatforms.Current,
                Task.FromResult(spec),
                tempDiskPath: null,
                networkOptions: null,
                TestContext.Current.CancellationToken
            )
        );
        Assert.Equal($"Creating the VM failed: {error.Message}", e.Message);
        Assert.Same(error, e.InnerException);
    }

    private sealed class FailingBackend(Exception error) : IVmBackend
    {
        public Task<IVmInstance> CreateAsync(
            Task<VmSpec> spec,
            string? tempDiskPath,
            CancellationToken ct
        ) => Task.FromException<IVmInstance>(error);
    }

    private static readonly NetworkOptions s_pickedPort = new() { Ports = { new(0, 80) } };

    [Fact]
    public async Task APickedPortThatAnotherProcessTakesIsReplaced()
    {
        using PortTakingBackend backend = new(times: 2);
        (IVmInstance vm, VmNetwork? network) = await CreateVmAsync(backend);
        await using (vm)
        {
            Assert.Equal(3, backend.Networks.Select(n => n.Ports[0].HostPort).Distinct().Count());
            Assert.Same(backend.Networks[^1], network); // what LinuxVm.Ports reports
        }
    }

    [Fact]
    public async Task PickingAPortEndsAfterAFewAttempts()
    {
        using PortTakingBackend backend = new(times: int.MaxValue);
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            CreateVmAsync(backend)
        );
        Assert.Equal(3, backend.Networks.Count);
        int last = backend.Networks[^1].Ports[0].HostPort;
        Assert.Contains($"127.0.0.1:{last}/tcp", e.Message, StringComparison.Ordinal);
        Assert.Contains("already in use", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherFailureOfOpenVmmIsAVmFailure()
    {
        VmBackendException error = new("OpenVMM CreateVM failed: no reason", "console tail");
        VmFailedException e = await Assert.ThrowsAsync<VmFailedException>(() =>
            CreateVmAsync(new FailingBackend(error))
        );
        Assert.Equal(error.Message, e.Message);
        Assert.Equal("console tail", e.ConsoleTail);
    }

    /// <summary>With one forwarded port, for which the library picks the host port.</summary>
    private static Task<(IVmInstance Vm, VmNetwork? Network)> CreateVmAsync(IVmBackend backend)
    {
        VmSpec spec = new()
        {
            KernelPath = "",
            InitrdPath = "",
            KernelCmdline = "",
            Network = NetworkPlan.Create(s_pickedPort, HostPlatforms.Current),
        };
        return VmBoot.CreateVmAsync(
            backend,
            HostPlatforms.Current,
            Task.FromResult(spec),
            tempDiskPath: null,
            s_pickedPort,
            TestContext.Current.CancellationToken
        );
    }

    /// <summary>The first <paramref name="times"/> times, another process has the port before openvmm can bind it.</summary>
    private sealed class PortTakingBackend(int times) : IVmBackend, IDisposable
    {
        private readonly List<TcpListener> _others = [];

        public List<VmNetwork> Networks { get; } = [];

        public async Task<IVmInstance> CreateAsync(
            Task<VmSpec> spec,
            string? tempDiskPath,
            CancellationToken ct
        )
        {
            VmNetwork network = Require.NotNull((await spec).Network);
            Networks.Add(network);
            if (Networks.Count > times)
                return new FakeVm(_ => throw new IOException("No agent."));
            TcpListener other = new(IPAddress.Loopback, network.Ports[0].HostPort);
            _others.Add(other);
            other.Start();
            throw new VmBackendException("OpenVMM CreateVM failed: address in use", "");
        }

        public void Dispose()
        {
            foreach (TcpListener other in _others)
                other.Dispose();
        }
    }

    private static readonly LinuxVmOptions Valid = new() { Image = "alpine" };

    [Fact]
    public void ACachedImageIsUsedByDefault() => Assert.Equal(PullPolicy.IfMissing, Valid.Pull);

    [Fact]
    public void TheSmallestValuesAreValid() =>
        (
            Valid with
            {
                Cpus = 1,
                MemoryMb = 128,
                StartTimeout = TimeSpan.FromTicks(1),
                KernelArguments = ["loglevel=7"],
            }
        ).Validate();

    [Theory]
    [InlineData(0, 512, 1, nameof(LinuxVmOptions.Cpus))]
    [InlineData(-1, 512, 1, nameof(LinuxVmOptions.Cpus))]
    [InlineData(1, 127, 1, nameof(LinuxVmOptions.MemoryMb))]
    [InlineData(1, 512, 0, nameof(LinuxVmOptions.StartTimeout))]
    [InlineData(1, 512, -1, nameof(LinuxVmOptions.StartTimeout))]
    public void OutOfRangeValuesNameTheirOption(int cpus, int memoryMb, int timeoutS, string option)
    {
        ArgumentOutOfRangeException e = Assert.Throws<ArgumentOutOfRangeException>(() =>
            (
                Valid with
                {
                    Cpus = cpus,
                    MemoryMb = memoryMb,
                    StartTimeout = TimeSpan.FromSeconds(timeoutS),
                }
            ).Validate()
        );
        Assert.Equal(option, e.ParamName);
    }

    [Fact]
    public void AsManyCpusAsTheKernelCanUseAreValid()
    {
        int most = LinuxVmOptions.MaxCpus(RuntimeAssets.IsArm64);
        (Valid with { Cpus = most }).Validate();
        ArgumentOutOfRangeException e = Assert.Throws<ArgumentOutOfRangeException>(() =>
            (Valid with { Cpus = most + 1 }).Validate()
        );
        Assert.Equal(nameof(LinuxVmOptions.Cpus), e.ParamName);
    }

    [Theory]
    [InlineData("x86_64", false)]
    [InlineData("aarch64", true)]
    public void TheCpuLimitIsTheKernels(string arch, bool arm64)
    {
        string prebuilt = Path.Combine(RepositoryRoot(), "kernel", "prebuilt");
        string[] configs =
        [
            .. Directory
                .GetDirectories(prebuilt)
                .Select(build => Path.Combine(build, arch, "config"))
                .Where(File.Exists),
        ];
        Assert.NotEmpty(configs);
        Assert.All(configs, config =>
            Assert.Contains(
                $"CONFIG_NR_CPUS={LinuxVmOptions.MaxCpus(arm64)}",
                File.ReadAllLines(config)
            )
        );
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MicroVM.slnx")))
            dir = dir.Parent;
        return Require.NotNull(dir).FullName;
    }

    [Theory]
    [InlineData("ghcr.io", "user", "token")]
    [InlineData("localhost:5000", "user", "with: colon and space")]
    public void CredentialsAreAccepted(string registry, string username, string password) =>
        (Valid with { RegistryCredentials = new(registry, username, password) }).Validate();

    [Theory]
    [InlineData("", "user", "hunter2", nameof(RegistryCredentials.Registry))]
    [InlineData("https://ghcr.io", "user", "hunter2", nameof(RegistryCredentials.Registry))]
    [InlineData("ghcr.io/org", "user", "hunter2", nameof(RegistryCredentials.Registry))]
    [InlineData("ghcr.io", "", "hunter2", nameof(RegistryCredentials.Username))]
    [InlineData("ghcr.io", "a:b", "hunter2", nameof(RegistryCredentials.Username))]
    [InlineData("ghcr.io", "user", "", nameof(RegistryCredentials.Password))]
    [InlineData("ghcr.io", "user", "hunter2\n", nameof(RegistryCredentials.Password))]
    public void UnusableCredentialsAreRejectedWithoutQuotingThePassword(
        string registry,
        string username,
        string password,
        string part
    )
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() =>
            (Valid with { RegistryCredentials = new(registry, username, password) }).Validate()
        );
        Assert.Equal(part, e.ParamName);
        Assert.DoesNotContain("hunter2", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PrintedOptionsDoNotShowThePassword()
    {
        LinuxVmOptions options = Valid with
        {
            RegistryCredentials = new("ghcr.io", "user", "hunter2"),
        };
        Assert.Contains("ghcr.io", options.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", options.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            "hunter2",
            Require.NotNull(options.RegistryCredentials).ToLogin().ToString(),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void AMainProcessThatCannotStartIsRejected()
    {
        AssertRejected(nameof(LinuxVmOptions.Command), Valid with { Entrypoint = [] });
        AssertRejected(
            nameof(LinuxVmOptions.Command),
            Valid with
            {
                Entrypoint = [],
                Command = ["", "x"],
            }
        );
        AssertRejected(nameof(LinuxVmOptions.Entrypoint), Valid with { Entrypoint = ["", "x"] });
        AssertRejected(
            nameof(LinuxVmOptions.StartMainProcess),
            Valid with
            {
                StartMainProcess = false,
                Command = ["x"],
            }
        );
        AssertRejected(
            nameof(LinuxVmOptions.StartMainProcess),
            Valid with
            {
                StartMainProcess = false,
                Entrypoint = [],
            }
        );
        (Valid with { StartMainProcess = false }).Validate();
        (Valid with { Command = [] }).Validate(); // the image's entrypoint without arguments
        (Valid with { Command = ["echo", ""] }).Validate();

        static void AssertRejected(string option, LinuxVmOptions options) =>
            Assert.Equal(option, Assert.Throws<ArgumentException>(options.Validate).ParamName);
    }

    /// <summary>Before the image is downloaded, and also without a main process: later commands would all fail.</summary>
    [Fact]
    public void WhatNoCommandCouldStartWithIsRejected()
    {
        LinuxVmOptions[] invalid =
        [
            Valid with
            {
                Environment = new Dictionary<string, string> { ["A=B"] = "x" },
            },
            Valid with
            {
                StartMainProcess = false,
                WorkingDirectory = "relative",
            },
            Valid with
            {
                User = "a\0b",
            },
            Valid with
            {
                Command = ["echo", new string('x', 1024 * 1024)],
            },
        ];
        Assert.All(invalid, options => Assert.Throws<ArgumentException>(options.Validate));
    }

    /// <summary>An app may fill the same options differently for its next VM.</summary>
    [Fact]
    public void AVmsOptionsDoNotChangeWithTheApps()
    {
        List<string> command = ["a"];
        List<string> entrypoint = ["b"];
        List<string> kernelArguments = ["c"];
        Dictionary<string, string> environment = new() { ["A"] = "1" };
        List<PortForward> ports = [new(8080, 80)];
        List<NetworkRule> rules = [NetworkRule.Allow("10.0.0.0/8")];
        List<Share> shares = [new(_dir, "/work")];
        HostCommandCollection hostCommands = new() { { "one", (_, _) => Task.CompletedTask } };
        LinuxVmOptions options = Valid with
        {
            Command = command,
            Entrypoint = entrypoint,
            KernelArguments = kernelArguments,
            Environment = environment,
            Network = new NetworkOptions { Ports = ports, Rules = rules },
            Shares = shares,
            HostCommands = hostCommands,
        };
        LinuxVmOptions copy = options.Copy();

        command.Clear();
        entrypoint.Clear();
        kernelArguments.Clear();
        environment.Clear();
        ports.Clear();
        rules.Clear();
        shares.Clear();
        hostCommands.Add("two", (_, _) => Task.CompletedTask);
        Assert.Equal(["a"], copy.Command);
        Assert.Equal(["b"], copy.Entrypoint);
        Assert.Equal(["c"], copy.KernelArguments);
        Assert.Equal("1", Require.NotNull(copy.Environment)["A"]);
        Assert.Single(Require.NotNull(copy.Network).Ports);
        Assert.Single(Require.NotNull(copy.Network).Rules);
        Assert.Single(copy.Shares);
        Assert.Single(copy.HostCommands);
        Assert.Null(Valid.Copy().Command); // not given, which isn't the same as empty
    }

    [Fact]
    public void AMissingImageIsRejected()
    {
        // Image is `required`, but a caller without nullable checks can still set it to null.
#nullable disable
        LinuxVmOptions options = Valid with { Image = null };
#nullable restore
        ArgumentNullException e = Assert.Throws<ArgumentNullException>(() => options.Validate());
        Assert.Equal(nameof(LinuxVmOptions.Image), e.ParamName);
    }

    [Fact]
    public void RuntimeDirectoryIsUsedWhenItHasTheFiles()
    {
        string kernel = RuntimeAssets.IsArm64 ? "Image" : "vmlinux";
        foreach (string name in new[] { HostPlatforms.Current.OpenVmmFileName, kernel, "init" })
            File.WriteAllBytes(Path.Combine(_dir, name), [1]);
        RuntimeAssets assets = RuntimeAssets.Locate(_dir, HostPlatforms.Current);
        Assert.Equal(Path.Combine(_dir, HostPlatforms.Current.OpenVmmFileName), assets.OpenVmm);
        Assert.Equal(Path.Combine(_dir, kernel), assets.Kernel);
        Assert.Equal(Path.Combine(_dir, "init"), assets.Agent);
    }

    [Fact]
    public void ARuntimeDirectoryWithoutTheFilesFailsWithoutLookingElsewhere()
    {
        File.WriteAllBytes(Path.Combine(_dir, HostPlatforms.Current.OpenVmmFileName), [1]);
        LinuxVmException e = Assert.Throws<LinuxVmException>(() =>
            RuntimeAssets.Locate(_dir, HostPlatforms.Current)
        );
        Assert.Contains(_dir, e.Message, StringComparison.Ordinal);
        Assert.Contains("RuntimeDirectory", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("microvm-runtime", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutNestedVirtualizationKvmInitcallsAreSkippedOnX64()
    {
        Assert.Equal(
            ["initcall_blacklist=svm_init,vt_init"],
            VmBoot.NestedArguments(nested: false, arm64: false)
        );
        Assert.Empty(VmBoot.NestedArguments(nested: true, arm64: false));
        Assert.Empty(VmBoot.NestedArguments(nested: false, arm64: true));
    }

    [Fact]
    public void NestedVirtualizationOnAHostWithoutItIsRefusedWithTheReason()
    {
        HostCheck without = new(true, null, false, "Turn it on like this.");
        HostNotSupportedException e = Assert.Throws<HostNotSupportedException>(() =>
            VmBoot.CheckNested(requested: true, without)
        );
        Assert.Contains("Turn it on like this.", e.Message, StringComparison.Ordinal);

        VmBoot.CheckNested(requested: false, without);
        VmBoot.CheckNested(requested: true, without with { NestedVirtualization = true });
    }
}
