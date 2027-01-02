#:sdk Cake.Sdk@7.1.0
// Builds the parts `dotnet build` can't: the guest agent, the guest kernel, openvmm, the staged runtime, the packages.
//
//   dotnet run build/build.cs -- --target=Stage   [--rid=win-x64|linux-x64|linux-arm64|osx-arm64]
//   dotnet run build/build.cs -- --target=Agent   [--rid=linux-musl-x64|linux-musl-arm64] [--memory=MB]
//   dotnet run build/build.cs -- --target=Kernel  [--arch=x86_64|aarch64] [--memory=MB]
//   dotnet run build/build.cs -- --target=KernelUpdate [--to=VERSION] [--memory=MB]
//   dotnet run build/build.cs -- --target=OpenVmm [--rid=win-x64|linux-x64|linux-arm64|osx-arm64] [--memory=MB] [--work-dir=DIR]
//   dotnet run build/build.cs -- --target=OpenVmmTest [--rid=win-x64|linux-x64|osx-arm64] [--memory=MB] [--work-dir=DIR]
//   dotnet run build/build.cs -- --target=Upload
//   dotnet run build/build.cs -- --target=Pack    [--version-suffix=SUFFIX] [--publish]
//
// The built openvmm and kernel files are assets of GitHub releases. git has only their hashes (SHA256SUMS) and build facts.
// Stage downloads the ones that aren't here. Upload adds the ones built here to their releases, with the GitHub CLI (gh,
// logged in), from a pushed commit that has their hashes.
// Pack --publish makes packages fit for nuget.org: it needs a clean, pushed commit and builds both agents from it. Their
// version is one patch above the newest there, or VersionPrefix (Directory.Build.props) when that is higher. It
// puts them in a draft release on GitHub (with gh), and prints the commands that push them to nuget.org and then publish
// that release.
// Linux builds run in a VM, made by the MicroVM.NET release that build/LinuxBuild references, not by this source.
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
const string KernelImage =
    "ubuntu:24.04@sha256:541f4bc68ba6724c7bbf055e3f8e9fd1be134f690a5521a22e7904249ed82f09";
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
    "fuse",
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
    .Does(async () => await Stage(Choice("rid", hostRid, hostRids)));

Task("Agent")
    .Description("Publishes the agent, a static Native AOT binary, to artifacts/agent/<rid>.")
    .Does(() =>
        PublishAgent(Choice("rid", AgentRid(hostRid), "linux-musl-x64", "linux-musl-arm64"), [])
    );

Task("Kernel")
    .Description("Builds the guest kernel into kernel/prebuilt.")
    .Does(() => BuildKernel(Choice("arch", "x86_64", guestArchitectures)));

Task("KernelUpdate")
    .Description("Pins the newest kernel of the same series and builds it for x64 and arm64.")
    .Does(async () => await UpdateKernel());

Task("OpenVmm")
    .Description("Builds the pinned, patched openvmm into third_party/openvmm/prebuilt.")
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

Task("Upload")
    .Description("Adds the openvmm and kernel files built here to their GitHub releases.")
    .Does(async () => await Upload());

Task("Pack")
    .Description("Stages every runtime and builds all the packages into artifacts/packages.")
    .Does(async () => await Pack());

RunTarget(Argument("target", "Stage"));

async Task Stage(string rid)
{
    string agentRid = AgentRid(rid);
    string agent = $"artifacts/agent/{agentRid}/init";
    Require(agent, $"--target=Agent --rid={agentRid}");

    PatchSet patches = ReadPatchSet();
    Prebuilt openVmm = OpenVmmBinary(patches, rid);
    string kernelId = KernelId();
    Prebuilt kernel = KernelBinary(kernelId, GuestArch(rid));
    await Fetch(openVmm);
    await Fetch(kernel);

    string stage = $"artifacts/runtime/{rid}";
    CleanDirectory(InRepo(stage));
    EnsureDirectoryExists(InRepo($"{stage}/licenses"));
    void Copy(string from, string to) => IOFile.Copy(InRepo(from), InRepo($"{stage}/{to}"));

    Copy(openVmm.File, openVmm.Name);
    Copy(kernel.File, kernel.Name);
    Copy(agent, "init");
    // The kernel is GPL-2.0, so its licence text, exact config and source go with it.
    Copy("kernel/prebuilt/GPL-2.0.txt", "licenses/kernel-GPL-2.0.txt");
    Copy($"{kernel.Directory}/config", "licenses/kernel-config");
    Copy($"{kernel.Directory}/SOURCE", "licenses/kernel-SOURCE");
    Copy("kernel/SOURCE-OFFER.txt", "licenses/kernel-SOURCE-OFFER.txt");
    Copy("third_party/openvmm/LICENSE", "licenses/openvmm-LICENSE");
    Copy($"{openVmm.Directory}/PATCHES.txt", "licenses/openvmm-PATCHES.txt");
    Copy("THIRD-PARTY-NOTICES.md", "licenses/THIRD-PARTY-NOTICES.md");
    Copy("LICENSE", "licenses/LICENSE");

    // This file ships in the package, so it has repository-relative paths only.
    List<string> versions =
    [
        $"openvmm={patches.Commit} + patch set {patches.Id} ({openVmm.File})",
        $"openvmm_sha256={Sha256(InRepo(openVmm.File))}",
        $"kernel={kernelId}",
        $"kernel_sha256={Sha256(InRepo(kernel.File))}",
        $"agent_sha256={Sha256(InRepo(agent))}",
    ];
    WriteLines($"{stage}/VERSIONS.txt", versions);
    Information($"Staged {stage}:\n  {string.Join("\n  ", versions)}");
}

// Fails on any trim or AOT warning, because warnings are errors.
void PublishAgent(string rid, string[] versionProperties)
{
    (string image, string script) = AgentRecipe(rid, versionProperties);
    LinuxBuild(
        ["--env", "MICROVM_LINUX_BUILD=1"], // see Directory.Build.props
        ["--workdir", "/src/src/MicroVM.Agent", image, "--", "sh", "-c", script]
    );
}

// The image that builds the agent for this RID, and the shell script.
(string Image, string Script) AgentRecipe(string rid, string[] versionProperties)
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
    return (AgentCrossImage, script);
}

void BuildKernel(string arch) =>
    LinuxBuild(
        ["--env", "CACHE=/src/artifacts/kernel-cache", KernelImage, "--", "sh", "-c"],
        [$"sh /src/kernel/toolchain.sh >/dev/null && sh /src/kernel/build.sh {arch}"]
    );

// After a failure it can be run again: it goes on with what is missing.
async Task UpdateKernel()
{
    await PinKernel();

    string id = KernelId();
    foreach (string arch in guestArchitectures)
    {
        // build.sh writes SOURCE last.
        if (!IOFile.Exists(InRepo($"{KernelDir(id, arch)}/SOURCE")))
            BuildKernel(arch);
    }

    foreach (string directory in IODirectory.GetDirectories(InRepo("kernel/prebuilt")))
    {
        string old = IOPath.GetFileName(directory);
        if (old == id)
            continue;
        foreach (string arch in guestArchitectures)
            await CompareKernels(old, id, arch);
        if (Output("git", $"status --porcelain -- kernel/prebuilt/{old}").Length > 0)
        {
            Warning($"Kept kernel/prebuilt/{old}: it has files that aren't committed.");
            continue;
        }
        IODirectory.Delete(directory, recursive: true);
        Information(
            $"Deleted kernel/prebuilt/{old}. The kernels are still in release kernel-{old}, the rest in git."
        );
    }
    Information(
        $"Kernel {id} is built. Stage it, run the VM tests on every host, commit and push, then run --target=Upload."
    );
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
async Task CompareKernels(string oldId, string newId, string arch)
{
    string oldDir = InRepo(KernelDir(oldId, arch));
    string newDir = InRepo(KernelDir(newId, arch));
    if (!IOFile.Exists($"{oldDir}/config"))
        return;
    // A clone has only the kernels it built or staged.
    await Fetch(KernelBinary(oldId, arch));
    await Fetch(KernelBinary(newId, arch));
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

static string KernelDir(string id, string arch) => $"kernel/prebuilt/{id}/{arch}";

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
    string publish = ""; // the version to publish
    if (HasArgument("publish"))
    {
        // Packages name the commit they were built from, and the kernel's source offer relies on it.
        CheckCommitIsPushed("--publish");
        await CheckUploaded();
        Version next = await NextVersion(suffix);
        publish = suffix.Length > 0 ? $"{next}-{suffix}" : $"{next}";
        HasDraftRelease($"v{publish}"); // fails now, not after the build, if gh isn't logged in or it's published
        versionProperties = [$"-p:VersionPrefix={next}", .. versionProperties];
        PublishAgent("linux-musl-x64", versionProperties);
        PublishAgent("linux-musl-arm64", versionProperties);
    }
    foreach (string rid in hostRids)
        await Stage(rid);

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
    if (publish.Length == 0)
        return;

    DraftRelease(publish, preview: suffix.Length > 0, IODirectory.GetFiles(output, "*.*nupkg"));
    // On Windows, NuGet finds no files for a pattern with forward slashes.
    string pattern = IOPath.Combine("artifacts", "packages", "*.nupkg");
    // GitHub refuses to label a preview "Latest".
    string latest = suffix.Length > 0 ? "" : " --latest";
    Information(
        "Ready to publish. This uploads all of them to nuget.org, and a version can't be replaced later:\n"
            + $"  dotnet nuget push \"{pattern}\" --source https://api.nuget.org/v3/index.json --api-key <key>\n"
            + "Then publish the draft release on GitHub:\n"
            + $"  gh release edit v{publish} --repo {RepositoryName()} --draft=false{latest}"
    );
}

// A GitHub release of the library, with its packages. It stays a draft, which only the repository's owner sees, until
// nuget.org has them: publishing it says that the version is out.
void DraftRelease(string version, bool preview, string[] packages)
{
    string tag = $"v{version}";
    string commit = Output("git", "rev-parse HEAD");
    string[] target = ["--repo", RepositoryName(), "--target", commit];
    if (HasDraftRelease(tag))
    {
        // Packed again: the notes may have been edited since, so only the packages and the commit change.
        Run("gh", ["release", "upload", tag, "--repo", RepositoryName(), "--clobber"], packages);
        Run("gh", ["release", "edit", tag], target);
    }
    else
    {
        string notes = $"""
            On nuget.org: https://www.nuget.org/packages/MicroVM.NET/{version}

            ```
            dotnet add package MicroVM.NET --version {version}
            ```

            [What was tested, and where]({RepositoryUrl()}/blob/{tag}/docs/test-runs.md)
            """;
        string[] kind = preview ? ["--draft", "--prerelease"] : ["--draft"];
        Run(
            "gh",
            ["release", "create", tag, .. target, .. kind],
            ["--title", version, "--notes", notes],
            packages
        );
    }
}

// Whether there is a draft for the tag. Only a login with write access sees drafts, so this goes through gh.
bool HasDraftRelease(string tag)
{
    using JsonDocument releases = JsonDocument.Parse(
        Output("gh", $"api repos/{RepositoryName()}/releases?per_page=100")
    );
    foreach (JsonElement release in releases.RootElement.EnumerateArray())
    {
        if (release.GetProperty("tag_name").GetString() != tag)
            continue;
        return release.GetProperty("draft").GetBoolean()
            ? true
            : throw new CakeException($"--publish: GitHub release {tag} is published already.");
    }
    return false;
}

// VersionPrefix, or one patch above the newest release on nuget.org when that is as high or higher. All the packages have
// the same version, so it is above the newest of any: an upload may have ended halfway.
async Task<Version> NextVersion(string suffix)
{
    Version next = Version.Parse(BuildProperty("VersionPrefix"));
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

void CheckCommitIsPushed(string option, string paths = ".")
{
    if (Output("git", $"status --porcelain -- {paths}").Length > 0)
        throw new CakeException($"{option}: there are uncommitted changes. Commit or remove them.");
    if (Output("git", "branch --remotes --contains HEAD").Length == 0)
        throw new CakeException($"{option}: this commit isn't on the remote. Push it first.");
}

// Downloads a binary that isn't here from its release, and checks it against the hash in git.
async Task Fetch(Prebuilt binary)
{
    // The folder is named after the pins, so without a hash in it they changed and nothing was built from them.
    string hash = RecordedHash(binary)
        ?? throw new CakeException(
            $"{binary.Directory}/SHA256SUMS has no hash of {binary.Name}. Run dotnet run build/build.cs -- {binary.BuildArguments}, and commit its output."
        );
    string file = InRepo(binary.File);
    if (IOFile.Exists(file))
    {
        if (Sha256(file) != hash)
            throw new CakeException(
                $"{binary.File} doesn't match the hash in its SHA256SUMS. Delete it to download the recorded one, or rebuild it."
            );
        return;
    }

    string url = $"{RepositoryUrl()}/releases/download/{binary.Release}/{binary.Asset}";
    Information($"Downloading {url}");
    using HttpClient http = new() { Timeout = TimeSpan.FromMinutes(15) };
    using HttpResponseMessage response = await http.GetAsync(url);
    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        throw new CakeException(
            $"Release {binary.Release} has no {binary.Asset} (yet). Run --target=Upload on the machine that built it, or build it here with {binary.BuildArguments}."
        );
    byte[] content = await response.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync();
    if (Convert.ToHexStringLower(SHA256.HashData(content)) != hash)
        throw new CakeException(
            $"{url} doesn't match the hash in {binary.Directory}/SHA256SUMS. Nothing was saved."
        );
    IOFile.WriteAllBytes(file, content);
    if (!OperatingSystem.IsWindows() && binary.Name == "openvmm")
        IOFile.SetUnixFileMode(
            file,
            IOFile.GetUnixFileMode(file)
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherExecute
        );
}

// Adds what this machine has built to the releases. Assets are never replaced: older commits have their hashes.
async Task Upload()
{
    // The release's tag names this commit. For the kernel it's part of the source that the GPL asks for.
    CheckCommitIsPushed("--target=Upload", "kernel third_party/openvmm build/build.cs");
    string commit = Output("git", "rev-parse HEAD");
    string repository = RepositoryName();
    string folder = InRepo("artifacts/upload");

    foreach (IGrouping<string, Prebuilt> release in PinnedBinaries().GroupBy(b => b.Release))
    {
        Dictionary<string, string>? assets = await ReleaseAssets(release.Key);
        CleanDirectory(folder);
        List<string> files = [];
        foreach (Prebuilt binary in release)
        {
            if (IsUploaded(binary, assets))
                continue;
            if (!IOFile.Exists(InRepo(binary.File)))
            {
                Warning(
                    $"{release.Key} still needs {binary.Asset}, which isn't here. Upload it from the machine that built it."
                );
                continue;
            }
            await Fetch(binary); // checks the hash
            // gh names an asset after its file.
            string file = IOPath.Combine(folder, binary.Asset);
            IOFile.Copy(InRepo(binary.File), file);
            files.Add(file);
        }

        if (files.Count == 0)
        {
            Information($"{release.Key}: nothing to upload.");
            continue;
        }
        if (assets is null)
            Run(
                "gh",
                ["release", "create", release.Key, "--repo", repository, "--target", commit],
                // GitHub never labels a pre-release "Latest", which would look like a release of the library.
                ["--prerelease", "--title", release.Key, "--notes", ReleaseNotes(release.Key)],
                [.. files]
            );
        else
            Run("gh", ["release", "upload", release.Key, "--repo", repository], [.. files]);
        Information(
            $"{release.Key}: uploaded {string.Join(", ", files.Select(IOPath.GetFileName))}"
        );
    }
    CleanDirectory(folder);
}

string ReleaseNotes(string release)
{
    if (!release.StartsWith("kernel-", StringComparison.Ordinal))
        return $"""
            `openvmm` as `build/build.cs` built it, for the runtime packages: OpenVMM commit {ReadPatchSet().Commit} with the patches in `third_party/openvmm/patches`. MIT licence (`third_party/openvmm/LICENSE`).

            `build/build.cs` downloads these files. To use the library, get the package from nuget.org.
            """;
    Dictionary<string, string> pins = ReadPins("kernel/VERSION");
    string version = pins["version"];
    string url = pins["url"];
    string hash = pins["sha256"];
    return $"""
        The guest kernel, for the runtime packages: unmodified Linux {version}, licensed under GPL-2.0-only (`kernel/prebuilt/GPL-2.0.txt`).

        Its complete corresponding source is {url} (SHA-256 `{hash}`), with the configurations in `kernel/prebuilt/{KernelId()}` and the build scripts, `build/build.cs` and `kernel`. Those are in the source code of this release, attached below. `kernel/SOURCE-OFFER.txt` is a written offer for all of it.

        `build/build.cs` downloads these files. To use the library, get the package from nuget.org.
        """;
}

// Packages must hold files that everyone can get, not ones that only this machine has.
async Task CheckUploaded()
{
    foreach (IGrouping<string, Prebuilt> release in PinnedBinaries().GroupBy(b => b.Release))
    {
        Dictionary<string, string>? assets = await ReleaseAssets(release.Key);
        foreach (Prebuilt binary in release)
            if (!IsUploaded(binary, assets))
                throw new CakeException(
                    $"--publish: release {release.Key} has no {binary.Asset}. Run --target=Upload on the machine that built it."
                );
    }
}

bool IsUploaded(Prebuilt binary, Dictionary<string, string>? assets)
{
    if (assets is null || !assets.TryGetValue(binary.Asset, out string? digest))
        return false;
    if (digest != $"sha256:{RecordedHash(binary)}")
        throw new CakeException(
            $"Release {binary.Release} has another {binary.Asset} than {binary.Directory}/SHA256SUMS names, and assets are never replaced. "
                + "Restore SHA256SUMS and delete the file next to it to use the released one. For another kernel, raise build= in kernel/VERSION."
        );
    return true;
}

// The release's assets with their digests, or null if there is no such release.
async Task<Dictionary<string, string>?> ReleaseAssets(string release)
{
    string repository = RepositoryName();
    using HttpClient http = new();
    http.DefaultRequestHeaders.UserAgent.ParseAdd("build.cs"); // GitHub's API refuses requests without one
    using HttpResponseMessage response = await http.GetAsync(
        $"https://api.github.com/repos/{repository}/releases/tags/{release}"
    );
    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        return null;
    using JsonDocument json = JsonDocument.Parse(
        await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync()
    );
    return json
        .RootElement.GetProperty("assets")
        .EnumerateArray()
        .ToDictionary(
            asset => asset.GetProperty("name").GetString() ?? "",
            asset => asset.GetProperty("digest").GetString() ?? ""
        );
}

Prebuilt[] PinnedBinaries()
{
    PatchSet patches = ReadPatchSet();
    string kernelId = KernelId();
    return
    [
        .. hostRids.Select(rid => OpenVmmBinary(patches, rid)),
        .. guestArchitectures.Select(arch => KernelBinary(kernelId, arch)),
    ];
}

static Prebuilt OpenVmmBinary(PatchSet patches, string rid) =>
    new(
        OpenVmmDir(patches, rid),
        OpenVmmName(rid),
        $"openvmm-{patches.ShortCommit}-{patches.Id}",
        rid == "win-x64" ? "openvmm-win-x64.exe" : $"openvmm-{rid}",
        $"--target=OpenVmm --rid={rid}"
    );

static Prebuilt KernelBinary(string id, string arch) =>
    new(
        KernelDir(id, arch),
        KernelName(arch),
        $"kernel-{id}",
        $"{KernelName(arch)}-{arch}",
        $"--target=Kernel --arch={arch}"
    );

// The hash that SHA256SUMS has for the binary, or null.
string? RecordedHash(Prebuilt binary)
{
    string sums = InRepo($"{binary.Directory}/SHA256SUMS");
    string suffix = $"  {binary.Name}";
    return IOFile.Exists(sums)
        ? IOFile
            .ReadLines(sums)
            .FirstOrDefault(line => line.EndsWith(suffix, StringComparison.Ordinal))
            ?[..^suffix.Length]
        : null;
}

string RepositoryUrl() => BuildProperty("RepositoryUrl");

// owner/name
string RepositoryName() => new Uri(RepositoryUrl()).AbsolutePath.Trim('/');

string BuildProperty(string name) =>
    XDocument.Load(InRepo("Directory.Build.props")).Descendants(name).Single().Value;

string Output(string program, string arguments)
{
    ProcessSettings settings = new()
    {
        Arguments = arguments,
        WorkingDirectory = repo,
        RedirectStandardOutput = true,
    };
    int exitCode = StartProcess(program, settings, out IEnumerable<string> output);
    return exitCode == 0
        ? string.Join('\n', output)
        : throw new CakeException($"{program} {arguments} failed (exit code {exitCode}).");
}

// Runs a command in a VM with the repository at /src. The arguments are LinuxBuild's: options, image, --, command.
void LinuxBuild(params string[][] arguments)
{
    string[] memory = HasArgument("memory") ? ["--memory", Argument<string>("memory")] : [];
    Run(
        "dotnet",
        ["run", "--project", InRepo("build/LinuxBuild"), "-c", "Release", "--"],
        memory,
        ["--share", repo, "/src"],
        [.. arguments.SelectMany(part => part)]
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

/// <summary>A built openvmm or kernel. git has its folder with the hash, and a GitHub release has the file.</summary>
internal sealed record Prebuilt(
    string Directory,
    string Name,
    string Release,
    string Asset,
    string BuildArguments
)
{
    public string File => $"{Directory}/{Name}";
}
