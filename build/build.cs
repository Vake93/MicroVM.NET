#:sdk Cake.Sdk@7.1.0
// Builds the parts `dotnet build` can't: the guest agent, the guest kernel, openvmm, the staged runtime, the packages.
//
//   dotnet run build/build.cs -- --target=Stage   [--rid=win-x64|linux-x64|linux-arm64|osx-arm64]
//   dotnet run build/build.cs -- --target=Agent   [--rid=linux-musl-x64|linux-musl-arm64] [--docker] [--memory=MB]
//   dotnet run build/build.cs -- --target=Kernel  [--arch=x86_64|aarch64] [--docker] [--memory=MB]
//   dotnet run build/build.cs -- --target=KernelUpdate [--to=VERSION] [--docker] [--memory=MB]
//   dotnet run build/build.cs -- --target=OpenVmm [--rid=win-x64|linux-x64|linux-arm64|osx-arm64] [--memory=MB] [--work-dir=DIR]
//   dotnet run build/build.cs -- --target=OpenVmmTest [--rid=win-x64|linux-x64|osx-arm64] [--memory=MB] [--work-dir=DIR]
//   dotnet run build/build.cs -- --target=Pack    [--version-suffix=SUFFIX] [--publish]
//
// Pack --publish makes packages fit for nuget.org: it needs a clean, pushed commit and builds both agents from it. Their
// version is one patch above the newest there, or VersionPrefix (Directory.Build.props) when that is higher. It doesn't
// upload them, but prints the command that does.
// Linux builds run in a VM from this library (build/LinuxBuild); --docker, where listed, uses a container instead.
// openvmm for win-x64 builds on Windows and for osx-arm64 on a Mac (signed there), natively.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using IODirectory = System.IO.Directory;
using IOFile = System.IO.File;
using IOPath = System.IO.Path;

// Build images are pinned by digest; ci.yml pins the same Alpine image.
const string AgentImage =
    "mcr.microsoft.com/dotnet/sdk:10.0-alpine-aot@sha256:e4be83b20d621e67254c8f1f196565b9e1a00d4a5c40f5134261c9026d7f2901";
const string AgentCrossImage =
    "mcr.microsoft.com/dotnet-buildtools/prereqs:azurelinux-3.0-net10.0-cross-arm64-musl@sha256:4e3a4cfd52d5f7fe06148ed017088770110d7272822820bff243a675af7d4b17";
const string RustImage =
    "rust:1.100.1-bookworm@sha256:ee8a3230f0354f37138a93947f3e75893448215e160623e125340aa2da114b1d";

// The SDK global.json names, for the cross image, which has none. The hash is in
// https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json
const string SdkVersion = "10.0.405";
const string SdkHash =
    "04194d97c08e371b9a91fa0617ad23dc6b228d3f7c776201c01af1433d569f95f3f30c88c6617c3bbc70f54eb8b4c4333a8b02bdb3ec80fb684dce54e2a37da5";

// Add a crate here when a patch changes one that isn't listed.
string[] PatchedCrates =
[
    "openvmm_entry",
    "membacking",
    "consomme",
    "net_consomme",
    "net_backend_resources",
    "virtio_vsock",
    "virt_hvf", // macOS only
    "virt_support_gic",
    "lxutil",
    "virtiofs",
];

string[] hostRids = ["win-x64", "linux-x64", "linux-arm64", "osx-arm64"];
string[] guestArchitectures = ["x86_64", "aarch64"];
string repo = IOPath.GetFullPath(
    IOPath.Combine(
        AppContext.GetData("EntryPointFileDirectoryPath") as string
            ?? throw new CakeException("Run this with dotnet run."),
        ".."
    )
);
string hostRid =
    OperatingSystem.IsWindows() ? "win-x64"
    : OperatingSystem.IsMacOS() ? "osx-arm64"
    : RuntimeInformation.OSArchitecture is System.Runtime.InteropServices.Architecture.Arm64
        ? "linux-arm64"
    : "linux-x64";

Task("Stage")
    .Description(
        "Gathers openvmm, the kernel, the agent and licences into artifacts/runtime/<rid>."
    )
    .Does(() => Stage(Choice("rid", hostRid, hostRids)));

Task("Agent")
    .Description("Publishes the agent, a static Native AOT binary, to artifacts/agent/<rid>.")
    .Does(() =>
        PublishAgent(Choice("rid", AgentRid(hostRid), "linux-musl-x64", "linux-musl-arm64"), [])
    );

Task("Kernel")
    .Description("Builds the guest kernel into kernel/prebuilt (committed).")
    .Does(() => BuildKernel(Choice("arch", "x86_64", guestArchitectures)));

Task("KernelUpdate")
    .Description("Pins the newest kernel of the same series and builds it for x64 and arm64.")
    .Does(async () => await UpdateKernel());

Task("OpenVmm")
    .Description(
        "Builds the pinned, patched openvmm into third_party/openvmm/prebuilt (committed)."
    )
    .Does(() =>
    {
        string rid = Choice("rid", OpenVmmDefaultRid(), hostRids);
        if (rid == "win-x64")
            BuildOpenVmmForWindows();
        else if (rid == "osx-arm64")
            BuildOpenVmmForMac();
        else
            BuildOpenVmmForLinux(rid);
    });

Task("OpenVmmTest")
    .Description("Runs OpenVMM's own unit tests for the crates our patches change.")
    .Does(() =>
        TestOpenVmm(Choice("rid", OpenVmmDefaultRid(), "win-x64", "linux-x64", "osx-arm64"))
    );

Task("Pack")
    .Description("Stages every runtime and builds all the packages into artifacts/packages.")
    .Does(async () => await Pack());

RunTarget(Argument("target", "Stage"));

void Stage(string rid)
{
    string openVmmName = OpenVmmName(rid);
    string arch = GuestArch(rid);
    string kernelName = KernelName(arch);
    string agentRid = AgentRid(rid);

    PatchSet patches = ReadPatchSet();
    string openVmmDir = OpenVmmDir(patches, rid);
    string openVmm = $"{openVmmDir}/{openVmmName}";
    string kernelId = KernelId();
    string kernelDir = $"kernel/prebuilt/{kernelId}/{arch}";
    string agent = $"artifacts/agent/{agentRid}/init";

    // openvmm and the kernel are committed: a missing one means its pin or patches changed without a rebuild.
    Require(openVmm, $"--target=OpenVmm --rid={rid}, and commit its output");
    Require($"{kernelDir}/{kernelName}", $"--target=Kernel --arch={arch}, and commit its output");
    Require(agent, $"--target=Agent --rid={agentRid}");
    CheckRecordedHash(openVmmDir, openVmmName);
    CheckRecordedHash(kernelDir, kernelName);

    string stage = $"artifacts/runtime/{rid}";
    CleanDirectory(InRepo(stage));
    EnsureDirectoryExists(InRepo($"{stage}/licenses"));
    void Copy(string from, string to) => IOFile.Copy(InRepo(from), InRepo($"{stage}/{to}"));

    Copy(openVmm, openVmmName);
    Copy($"{kernelDir}/{kernelName}", kernelName);
    Copy(agent, "init");
    // The kernel is GPL-2.0, so its licence text, exact config and source go with it.
    Copy("kernel/prebuilt/GPL-2.0.txt", "licenses/kernel-GPL-2.0.txt");
    Copy($"{kernelDir}/config", "licenses/kernel-config");
    Copy($"{kernelDir}/SOURCE", "licenses/kernel-SOURCE");
    Copy("kernel/SOURCE-OFFER.txt", "licenses/kernel-SOURCE-OFFER.txt");
    Copy("third_party/openvmm/LICENSE", "licenses/openvmm-LICENSE");
    Copy($"{openVmmDir}/PATCHES.txt", "licenses/openvmm-PATCHES.txt");
    Copy("THIRD-PARTY-NOTICES.md", "licenses/THIRD-PARTY-NOTICES.md");
    Copy("LICENSE", "licenses/LICENSE");

    // This file ships in the package, so it has repository-relative paths only.
    List<string> versions =
    [
        $"openvmm={patches.Commit} + patch set {patches.Id} ({openVmm})",
        $"kernel={kernelId}",
        $"agent_sha256={Sha256(InRepo(agent))}",
    ];
    // Tells PublishAgent whether this runtime can boot the VM that builds the next agent. CI's agent has no such file.
    string protocolFile = InRepo($"artifacts/agent/{agentRid}/protocol");
    if (IOFile.Exists(protocolFile))
        versions.Add($"agent_protocol={IOFile.ReadAllText(protocolFile).Trim()}");
    WriteLines($"{stage}/VERSIONS.txt", versions);
    Information($"Staged {stage}:\n  {string.Join("\n  ", versions)}");
}

// Fails on any trim or AOT warning, because warnings are errors.
void PublishAgent(string rid, string[] versionProperties)
{
    string protocol = Regex
        .Match(
            IOFile.ReadAllText(InRepo("src/MicroVM.Protocol/AgentProtocol.cs")),
            @"Version\s*=\s*(\d+)"
        )
        .Groups[1]
        .Value;
    bool docker = HasArgument("docker");
    if (!docker && !StagedAgentSpeaks(protocol))
    {
        Information(
            $"No staged agent speaks protocol {protocol}, so this build runs in Docker. Later builds run in a VM."
        );
        docker = true;
    }

    (string image, string packages, string script) = AgentRecipe(rid, versionProperties);
    const string ContainerBuild = "MICROVM_CONTAINER_BUILD=1"; // see Directory.Build.props
    const string Project = "/src/src/MicroVM.Agent";
    if (docker)
    {
        string tool = ContainerTool();
        string[] limits = [];
        if (tool == "container")
        {
            // Its default of 1 GB is too little for an AOT publish.
            limits = ["-m", "4g"];
            // Apple's container has no named volumes like Docker's: the NuGet cache is a host folder.
            packages = IOPath.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library/Caches/microvm",
                packages
            );
            EnsureDirectoryExists(packages);
        }
        Run(
            tool,
            [
                "run",
                "--rm",
                .. limits,
                "-v",
                $"{repo}:/src",
                "-v",
                $"{packages}:/root/.nuget/packages",
            ],
            ["-e", ContainerBuild, "-w", Project, image, "sh", "-c", script]
        );
    }
    else
        LinuxBuild([
            "--env",
            ContainerBuild,
            "--workdir",
            Project,
            image,
            "--",
            "sh",
            "-c",
            script,
        ]);
    WriteLines($"artifacts/agent/{rid}/protocol", [protocol]);
}

// The image that builds the agent for this RID, its NuGet cache volume (used with --docker) and the shell script.
(string Image, string Packages, string Script) AgentRecipe(string rid, string[] versionProperties)
{
    string output = $"/src/artifacts/agent/{rid}";
    string publish = string.Join(' ', ["publish -c Release -r", rid, .. versionProperties]);
    bool arm64Host = GuestArch(hostRid) == "aarch64";
    if (arm64Host && rid != "linux-musl-arm64")
        throw new CakeException($"{rid}: an arm64 host builds only the linux-musl-arm64 agent.");
    // The SDK image is multi-architecture, so an arm64 host builds the arm64 agent natively, like x64 builds x64.
    if (rid != "linux-musl-arm64" || arm64Host)
        return (
            AgentImage,
            "microvm-nuget",
            string.Join(
                " && ",
                "apk add --no-cache -q gcompat libstdc++ file >/dev/null",
                $"dotnet {publish} -o {output}",
                $"file {output}/init",
                $"ls -l {output}/init"
            )
        );

    // Cross-compiled on x64: the image (x64 only) has clang, lld and an arm64 musl sysroot.
    using JsonDocument globalJson = JsonDocument.Parse(IOFile.ReadAllText(InRepo("global.json")));
    string? sdk = globalJson.RootElement.GetProperty("sdk").GetProperty("version").GetString();
    if (sdk != SdkVersion)
        throw new CakeException(
            $"global.json names SDK {sdk}, build.cs {SdkVersion}. Update the version and hash in build.cs."
        );
    string script = string.Join(
        " && ",
        $"curl -fsSL https://builds.dotnet.microsoft.com/dotnet/Sdk/{SdkVersion}/dotnet-sdk-{SdkVersion}-linux-x64.tar.gz -o /tmp/sdk.tar.gz",
        $"echo '{SdkHash}  /tmp/sdk.tar.gz' | sha512sum -c -",
        "mkdir -p /tmp/dotnet",
        "tar -xzf /tmp/sdk.tar.gz -C /tmp/dotnet",
        "rm /tmp/sdk.tar.gz",
        $"/tmp/dotnet/dotnet {publish} -p:SysRoot=/crossrootfs/arm64 -p:LinkerFlavor=lld -o {output}",
        $"ls -l {output}/init"
    );
    return (AgentCrossImage, "microvm-nuget-cross", script);
}

// Docker, or on a Mac without it Apple's container, whose run takes the same options.
static string ContainerTool()
{
    if (!OperatingSystem.IsMacOS() || OnPath("docker"))
        return "docker";
    return OnPath("container")
        ? "container"
        : throw new CakeException("Neither docker nor Apple's container is installed.");

    static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(IOPath.PathSeparator)
            .Any(folder => IOFile.Exists(IOPath.Combine(folder, program)));
}

bool StagedAgentSpeaks(string protocol)
{
    string versions = InRepo($"artifacts/runtime/{hostRid}/VERSIONS.txt");
    return IOFile.Exists(versions)
        && IOFile.ReadLines(versions).Contains($"agent_protocol={protocol}");
}

void BuildKernel(string arch)
{
    if (HasArgument("docker"))
    {
        Run("docker", ["build", "-q", "-t", "microvm-kernel-build", InRepo("kernel")]);
        Run(
            "docker",
            ["run", "--rm", "-v", $"{repo}:/src", "-v", "microvm-kernel-work:/work"],
            ["microvm-kernel-build", "sh", "/src/kernel/build.sh", arch]
        );
        return;
    }

    string image = IOFile
        .ReadLines(InRepo("kernel/Dockerfile"))
        .First(line => line.StartsWith("FROM ", StringComparison.Ordinal))["FROM ".Length..]
        .Trim();
    StageAnyRuntime();
    LinuxBuild(
        ["--env", "CACHE=/src/artifacts/kernel-cache", image, "--", "sh", "-c"],
        [$"sh /src/kernel/toolchain.sh >/dev/null && sh /src/kernel/build.sh {arch}"]
    );
}

// After a failure it can be run again: it goes on with what is missing.
async Task UpdateKernel()
{
    await PinKernel();

    string id = KernelId();
    foreach (string arch in guestArchitectures)
    {
        // build.sh writes SOURCE last.
        if (!IOFile.Exists(InRepo($"kernel/prebuilt/{id}/{arch}/SOURCE")))
            BuildKernel(arch);
    }

    foreach (string directory in IODirectory.GetDirectories(InRepo("kernel/prebuilt")))
    {
        string old = IOPath.GetFileName(directory);
        if (old == id)
            continue;
        foreach (string arch in guestArchitectures)
            CompareKernels(old, id, arch);
        if (GitOutput($"status --porcelain -- kernel/prebuilt/{old}").Length > 0)
        {
            Warning($"Kept kernel/prebuilt/{old}: it has files that aren't committed.");
            continue;
        }
        IODirectory.Delete(directory, recursive: true);
        Information($"Deleted kernel/prebuilt/{old}. It is still in git.");
    }
    Information($"Kernel {id} is built. Stage it, run the VM tests on every host, then commit it.");
}

// Moves kernel/VERSION to --to, or to the newest release of the pinned series.
async Task PinKernel()
{
    const string PinFile = "kernel/VERSION";
    Dictionary<string, string> pins = ReadPins(PinFile);
    string pinned = pins["version"];
    string series = pinned[..pinned.LastIndexOf('.')];
    using HttpClient http = new();

    string version = HasArgument("to") ? Argument<string>("to") : await NewestKernel(http, series);
    // Another series is a decision for docs/SPEC.md section 8, and git brings back an older build.
    if (
        !Regex.IsMatch(version, $@"^{Regex.Escape(series)}\.\d+$")
        || Version.Parse(version) < Version.Parse(pinned)
    )
        throw new CakeException($"{version}: use a {series} release, {pinned} or newer.");
    if (version == pinned)
    {
        Information($"kernel/VERSION already has {pinned}.");
        return;
    }

    string tarball = $"linux-{version}.tar.xz";
    string folder = new Uri(new Uri(pins["url"]), ".").AbsoluteUri;
    string sums = await http.GetStringAsync($"{folder}sha256sums.asc");
    Match sum = Regex.Match(
        sums,
        $@"^([0-9a-f]{{64}})  {Regex.Escape(tarball)}\r?$",
        RegexOptions.Multiline
    );
    if (!sum.Success)
        throw new CakeException($"{folder}sha256sums.asc doesn't list {tarball} (yet).");
    Dictionary<string, string> changed = new()
    {
        ["version"] = version,
        ["url"] = folder + tarball,
        ["sha256"] = sum.Groups[1].Value,
        ["build"] = "1",
    };
    string[] lines = IOFile.ReadAllLines(InRepo(PinFile));
    WriteLines(
        PinFile,
        lines.Select(line =>
        {
            string key = line.Split('=')[0];
            return changed.TryGetValue(key, out string? value) ? $"{key}={value}" : line;
        })
    );
    Information($"kernel/VERSION: {pinned} -> {version}");
}

async Task<string> NewestKernel(HttpClient http, string series)
{
    using JsonDocument releases = JsonDocument.Parse(
        await http.GetStringAsync("https://www.kernel.org/releases.json")
    );
    foreach (JsonElement release in releases.RootElement.GetProperty("releases").EnumerateArray())
    {
        string version = release.GetProperty("version").GetString() ?? "";
        if (!version.StartsWith($"{series}.", StringComparison.Ordinal))
            continue;
        if (release.GetProperty("iseol").GetBoolean())
            Warning($"kernel.org no longer maintains {series}: {version} is its last release.");
        return version;
    }
    throw new CakeException($"kernel.org no longer lists a {series} release.");
}

// Shows what a new release did to the size and to options that kernel/required.txt doesn't check.
void CompareKernels(string oldId, string newId, string arch)
{
    string oldDir = InRepo($"kernel/prebuilt/{oldId}/{arch}");
    string newDir = InRepo($"kernel/prebuilt/{newId}/{arch}");
    if (!IOFile.Exists($"{oldDir}/config"))
        return;
    Dictionary<string, string> before = ReadKernelConfig($"{oldDir}/config");
    Dictionary<string, string> after = ReadKernelConfig($"{newDir}/config");
    List<string> changes =
    [
        .. before
            .Keys.Union(after.Keys)
            .Order(StringComparer.Ordinal)
            .Select(option =>
                (
                    Option: option,
                    Old: before.GetValueOrDefault(option, "not set"),
                    New: after.GetValueOrDefault(option, "not set")
                )
            )
            .Where(change => change.Old != change.New)
            .Select(change => $"\n  {change.Option}: {change.Old} -> {change.New}"),
    ];
    long oldSize = new FileInfo($"{oldDir}/{KernelName(arch)}").Length;
    long newSize = new FileInfo($"{newDir}/{KernelName(arch)}").Length;
    Information(
        $"{arch}, {oldId} -> {newId}: {oldSize:N0} -> {newSize:N0} bytes, {changes.Count} changed options{string.Concat(changes)}"
    );
}

// The options that are set. One that is new and off, or was off and is gone, changes nothing in the kernel.
static Dictionary<string, string> ReadKernelConfig(string file) =>
    IOFile
        .ReadLines(file)
        .Where(line => line.StartsWith("CONFIG_", StringComparison.Ordinal))
        .Select(line => line.Split('=', 2))
        .ToDictionary(pair => pair[0], pair => pair[1]);

string KernelId()
{
    Dictionary<string, string> pins = ReadPins("kernel/VERSION");
    return $"{pins["version"]}-{pins["build"]}";
}

// The kernel's architecture for a host RID: guests have the host's.
static string GuestArch(string rid) =>
    rid.EndsWith("-arm64", StringComparison.Ordinal) ? "aarch64" : "x86_64";

static string AgentRid(string rid) =>
    GuestArch(rid) == "aarch64" ? "linux-musl-arm64" : "linux-musl-x64";

// Windows and Mac hosts build their own openvmm natively. A VM builds the Linux ones on any host, x64 unless --rid says so.
string OpenVmmDefaultRid() => OperatingSystem.IsLinux() ? "linux-x64" : hostRid;

// arm64: a flat Image is what OpenVMM loads there.
static string KernelName(string arch) => arch == "aarch64" ? "Image" : "vmlinux";

void BuildOpenVmmForLinux(string rid)
{
    string output = OpenVmmDir(ReadPatchSet(), rid);
    StageAnyRuntime();
    LinuxBuild(
        ["--env", $"OUT=/src/{output}", "--env", $"ARCH={GuestArch(rid)}", RustImage],
        ["--", "sh", "/src/third_party/openvmm/build-linux.sh"]
    );
    WriteBuildFacts(output, "openvmm");
}

void TestOpenVmm(string rid)
{
    if (rid is "win-x64" or "osx-arm64")
    {
        RequireNativeHost(rid);
        string source = CheckOutOpenVmm(ReadPatchSet());
        string[] packages = [.. PatchedCrates.SelectMany(crate => new[] { "-p", crate })];
        string[] skipped =
            rid == "osx-arm64"
                ?
                [
                    .. IOFile
                        .ReadLines(InRepo("third_party/openvmm/skipped-tests-macos.txt"))
                        .Where(line => line.Length > 0 && line[0] != '#'),
                ]
                : [];
        RunIn(
            source,
            "cargo",
            ["test", "--locked", "--lib", "--no-fail-fast"],
            packages,
            ["--", "--exact", .. skipped.SelectMany(test => new[] { "--skip", test })]
        );
        if (skipped.Length > 0)
            Information($"Skipped the {skipped.Length} tests in skipped-tests-macos.txt.");
        return;
    }
    StageAnyRuntime();
    LinuxBuild(
        ["--env", $"TEST_CRATES={string.Join(' ', PatchedCrates)}", RustImage],
        ["--", "sh", "/src/third_party/openvmm/build-linux.sh"]
    );
}

void RequireNativeHost(string rid)
{
    if (rid != hostRid)
        throw new CakeException(
            $"openvmm for {rid} builds only on {rid} itself; this is {hostRid}."
        );
}

// The pinned commit with our patches, ready for cargo. Discards any other change in the checkout.
// Needs git and Rust 1.97+. Windows: the MSVC toolchain and the Visual Studio C++ build tools with a Windows SDK.
// macOS: the Xcode command line tools.
string CheckOutOpenVmm(PatchSet patches)
{
    // A short path, because Rust builds hit MAX_PATH. On macOS, Caches: Application Support has a space in it.
    string work = Argument(
        "work-dir",
        OperatingSystem.IsMacOS()
            ? IOPath.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library/Caches/microvm/ob"
            )
            : IOPath.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "microvm",
                "ob"
            )
    );
    string source = IOPath.GetFullPath(IOPath.Combine(work, patches.ShortCommit));
    void Git(params string[] arguments) => Run("git", ["-C", source, .. arguments]);

    if (!DirectoryExists(IOPath.Combine(source, ".git")))
    {
        EnsureDirectoryExists(source);
        Git("init", "-q");
        Git("remote", "add", "origin", "https://github.com/microsoft/openvmm.git");
    }
    Git("fetch", "-q", "--depth", "1", "origin", patches.Commit);
    // --force and clean undo any earlier patching, so the patches always apply to the pristine commit.
    Git("-c", "core.autocrlf=false", "checkout", "-q", "--force", "FETCH_HEAD");
    Git("clean", "-q", "-fd", "-e", "target");
    foreach (string patch in patches.Files)
        Git("apply", "--whitespace=nowarn", patch);
    RunIn(source, "cargo", ["xflowey", "restore-packages"]);
    return source;
}

void BuildOpenVmmForWindows()
{
    RequireNativeHost("win-x64");
    // The symbols stay in openvmm.pdb, next to openvmm.exe in the checkout.
    BuildOpenVmmNatively(
        "win-x64",
        "x86_64-pc-windows-msvc",
        ["-Clink-arg=/PDBALTPATH:%_PDB%"],
        (_, _) => { }
    );
}

// Hypervisor.framework only serves a binary signed with its entitlement. An ad hoc signature is enough for that.
void BuildOpenVmmForMac()
{
    RequireNativeHost("osx-arm64");
    BuildOpenVmmNatively(
        "osx-arm64",
        "aarch64-apple-darwin",
        // The debug map would name every object file in the checkout; function names stay for backtraces.
        ["-Cstrip=debuginfo"],
        (source, built) =>
            Run(
                "codesign",
                ["--force", "--sign", "-", "--timestamp=none"],
                [
                    "--entitlements",
                    IOPath.Combine(source, "build_support/macos/entitlements.xml"),
                    built,
                ]
            )
    );
}

void BuildOpenVmmNatively(
    string rid,
    string target,
    string[] extraFlags,
    Action<string, string> finish
)
{
    PatchSet patches = ReadPatchSet();
    string source = CheckOutOpenVmm(patches);

    // Panic messages and debug paths embed local paths, with the builder's user name: map them to neutral prefixes.
    // Cargo joins every matching rustflags table, so this adds to OpenVMM's .cargo/config.toml.
    string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    string cargoHome = EnvironmentVariable("CARGO_HOME") ?? IOPath.Combine(profile, ".cargo");
    string rustupHome = EnvironmentVariable("RUSTUP_HOME") ?? IOPath.Combine(profile, ".rustup");
    string[] flags =
    [
        $"--remap-path-prefix={source}=/openvmm",
        $"--remap-path-prefix={cargoHome}=/cargo",
        $"--remap-path-prefix={rustupHome}=/rustup",
        .. extraFlags,
    ];
    string quoted = string.Join(',', flags.Select(flag => $"'{flag}'"));
    string config = $"target.{target}.rustflags=[{quoted}]";
    RunIn(source, "cargo", ["build", "--locked", "--release", "-p", "openvmm", "--config", config]);

    string name = OpenVmmName(rid);
    string built = IOPath.Combine(source, "target", "release", name);
    string text = Encoding.Latin1.GetString(IOFile.ReadAllBytes(built));
    if (text.Contains(profile, StringComparison.OrdinalIgnoreCase))
        throw new CakeException($"{built} still contains paths under {profile}; not copying it.");
    finish(source, built);
    Run(built, ["--version"]);

    string output = OpenVmmDir(patches, rid);
    EnsureDirectoryExists(InRepo(output));
    IOFile.Copy(built, InRepo($"{output}/{name}"), overwrite: true);
    WriteBuildFacts(output, name);
}

async Task Pack()
{
    string suffix = HasArgument("version-suffix") ? Argument<string>("version-suffix") : "";
    string[] versionProperties = suffix.Length > 0 ? [$"-p:VersionSuffix={suffix}"] : [];
    if (HasArgument("publish"))
    {
        CheckCommitIsPushed();
        Version next = await NextVersion(suffix);
        versionProperties = [$"-p:VersionPrefix={next}", .. versionProperties];
        PublishAgent("linux-musl-x64", versionProperties);
        PublishAgent("linux-musl-arm64", versionProperties);
    }
    foreach (string rid in hostRids)
        Stage(rid);

    string output = InRepo("artifacts/packages");
    CleanDirectory(output);
    // Packing MicroVM.NET also builds the runtime projects it references, but doesn't pack them: pack those first.
    string[] projects = [.. hostRids.Select(rid => $"MicroVM.Runtime.{rid}"), "MicroVM"];
    foreach (string project in projects)
        Run(
            "dotnet",
            ["pack", InRepo($"src/{project}/{project}.csproj"), "-c", "Release", "-o", output],
            // ContinuousIntegrationBuild: the assemblies name their sources /_/src/..., not this machine's folders.
            ["--nologo", "-p:ContinuousIntegrationBuild=true", .. versionProperties]
        );
    foreach (string package in IODirectory.GetFiles(output, "*.*nupkg"))
    {
        Information(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{IOPath.GetFileName(package)}  {new FileInfo(package).Length / 1048576.0:F1} MB"
            )
        );
    }
    if (HasArgument("publish"))
        Information(
            "Ready to publish. This uploads all of them, and a version can't be replaced later:\n"
                + "  dotnet nuget push \"artifacts/packages/*.nupkg\" --source https://api.nuget.org/v3/index.json --api-key <key>"
        );
}

// VersionPrefix, or one patch above the newest release on nuget.org when that is as high or higher. All the packages have
// the same version, so it is above the newest of any: an upload may have ended halfway.
async Task<Version> NextVersion(string suffix)
{
    XDocument props = XDocument.Load(InRepo("Directory.Build.props"));
    Version next = Version.Parse(props.Descendants("VersionPrefix").Single().Value);
    HashSet<string> published = [];
    using HttpClient http = new();
    foreach (string id in (string[])["", .. hostRids.Select(rid => $".runtime.{rid}")])
    {
        // Lists every version, unlisted ones too: their numbers can't be used again either.
        using HttpResponseMessage response = await http.GetAsync(
            $"https://api.nuget.org/v3-flatcontainer/microvm.net{id}/index.json"
        );
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            continue; // a new package
        using JsonDocument index = JsonDocument.Parse(
            await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync()
        );
        foreach (JsonElement version in index.RootElement.GetProperty("versions").EnumerateArray())
            published.Add(version.GetString() ?? "");
    }
    // A preview has a suffix, which doesn't parse: the release it leads to can still take its number.
    foreach (string version in published)
        if (Version.TryParse(version, out Version? release) && release >= next)
            next = new(release.Major, release.Minor, release.Build + 1);
    string full = suffix.Length > 0 ? $"{next}-{suffix}" : $"{next}";
    if (published.Contains(full.ToLowerInvariant()))
        throw new CakeException($"{full} is already on nuget.org. Use another --version-suffix.");
    Information($"Version {full}");
    return next;
}

// Packages name the commit they were built from, and the kernel's source offer relies on it.
void CheckCommitIsPushed()
{
    if (GitOutput("status --porcelain").Length > 0)
        throw new CakeException("--publish: there are uncommitted changes. Commit or remove them.");
    if (GitOutput("branch --remotes --contains HEAD").Length == 0)
        throw new CakeException("--publish: this commit isn't on the remote. Push it first.");
}

string GitOutput(string arguments)
{
    ProcessSettings settings = new()
    {
        Arguments = arguments,
        WorkingDirectory = repo,
        RedirectStandardOutput = true,
    };
    int exitCode = StartProcess("git", settings, out IEnumerable<string> output);
    return exitCode == 0
        ? string.Join('\n', output)
        : throw new CakeException($"git {arguments} failed (exit code {exitCode}).");
}

// Stages a runtime if none is. Any will do: restaging would ask for what the caller is about to build.
void StageAnyRuntime()
{
    if (!IOFile.Exists(InRepo($"artifacts/runtime/{hostRid}/VERSIONS.txt")))
        Run("dotnet", ["msbuild", InRepo("build/DevRuntime.proj"), "-t:Stage", "-v:m", "-nologo"]);
}

// Runs a command in a VM with the repository at /src. The arguments are LinuxBuild's: options, image, --, command.
void LinuxBuild(params string[][] arguments)
{
    Run("dotnet", ["build", InRepo("build/LinuxBuild"), "-c", "Release", "-v", "q", "-nologo"]);
    string name = OperatingSystem.IsWindows() ? "LinuxBuild.exe" : "LinuxBuild";
    string[] memory = HasArgument("memory") ? ["--memory", Argument<string>("memory")] : [];
    Run(
        InRepo($"build/LinuxBuild/bin/Release/net10.0/{name}"),
        [memory, ["--share", repo, "/src"], .. arguments]
    );
}

PatchSet ReadPatchSet()
{
    string[] files =
    [
        .. IODirectory
            .GetFiles(InRepo("third_party/openvmm/patches"), "*.patch")
            .Order(StringComparer.Ordinal),
    ];
    string description = string.Join(
        '\n',
        files.Select(file => $"{Sha256(file)}  {IOPath.GetFileName(file)}")
    );
    byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(description));
    string id = files.Length == 0 ? "local" : "p" + Convert.ToHexStringLower(hash.AsSpan(0, 4));
    return new(ReadPins("third_party/openvmm/VERSION")["commit"], id, description, files);
}

static string OpenVmmDir(PatchSet patches, string rid) =>
    $"third_party/openvmm/prebuilt/{patches.ShortCommit}-{patches.Id}/{rid}";

static string OpenVmmName(string rid) => rid == "win-x64" ? "openvmm.exe" : "openvmm";

// Stage checks the binary against SHA256SUMS.
void WriteBuildFacts(string directory, string binary)
{
    WriteLines($"{directory}/PATCHES.txt", [ReadPatchSet().Description]);
    WriteLines($"{directory}/SHA256SUMS", [$"{Sha256(InRepo($"{directory}/{binary}"))}  {binary}"]);
    Information($"Built {directory}/{binary}");
}

void CheckRecordedHash(string directory, string binary)
{
    string expected = $"{Sha256(InRepo($"{directory}/{binary}"))}  {binary}";
    if (!IOFile.ReadLines(InRepo($"{directory}/SHA256SUMS")).Contains(expected))
        throw new CakeException(
            $"{directory}/{binary} doesn't match the hash in its SHA256SUMS. Restore both with git, or rebuild them."
        );
}

void Require(string file, string arguments)
{
    if (!IOFile.Exists(InRepo(file)))
        throw new CakeException($"{file} not found. Run dotnet run build/build.cs -- {arguments}.");
}

// The name=value lines of a VERSION file.
Dictionary<string, string> ReadPins(string file) =>
    IOFile
        .ReadLines(InRepo(file))
        .Where(line => !line.StartsWith('#') && line.Contains('='))
        .Select(line => line.Split('=', 2))
        .ToDictionary(pair => pair[0], pair => pair[1]);

string Choice(string name, string fallback, params string[] allowed)
{
    string value = Argument(name, fallback);
    return allowed.Contains(value)
        ? value
        : throw new CakeException($"--{name}={value}: use {string.Join(", ", allowed)}.");
}

string InRepo(string path) => IOPath.Combine(repo, path);

void WriteLines(string file, IEnumerable<string> lines) =>
    IOFile.WriteAllText(InRepo(file), string.Concat(lines.Select(line => line + "\n")));

static string Sha256(string file)
{
    using FileStream stream = IOFile.OpenRead(file);
    return Convert.ToHexStringLower(SHA256.HashData(stream));
}

void Run(string program, params string[][] arguments) => RunIn(repo, program, arguments);

// Runs a program in this terminal. It must succeed.
void RunIn(string directory, string program, params string[][] arguments)
{
    ProcessStartInfo info = new(program, arguments.SelectMany(part => part))
    {
        WorkingDirectory = directory,
    };
    using Process process = Process.Start(info)
        ?? throw new CakeException($"{program} did not start.");
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new CakeException(
            $"{IOPath.GetFileName(program)} {info.ArgumentList.FirstOrDefault()} failed (exit code {process.ExitCode})."
        );
}

/// <summary>The pinned OpenVMM commit and our patches. A binary's folder name has the id, so one built from older patches is never staged.</summary>
internal sealed record PatchSet(string Commit, string Id, string Description, string[] Files)
{
    public string ShortCommit => Commit[..8];
}
