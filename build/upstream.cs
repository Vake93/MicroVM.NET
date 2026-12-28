// Checks for newer kernels and OpenVMM versions, and for security fixes we don't have yet. .github/workflows/upstream.yml
// runs it every day.
//
//   dotnet run build/upstream.cs -- [--summary] [--post] [--pin VERSION] [--vulns DIR]
//
// It prints what it finds. --post opens or updates GitHub issues instead (needs gh, signed in). --summary adds the weekly
// summary. To try it out, --pin pretends that an older kernel is pinned, and --vulns uses an existing clone of vulns.git.
//
// The kernel team gives nearly every fix a CVE, so one is urgent only if it is in code our kernel has
// (compiled-files.txt, written by kernel/build.sh), rated high or critical, and attackable over the network.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

const string VulnsUrl = "https://git.kernel.org/pub/scm/linux/security/vulns.git";
const string OpenVmm = "repos/microsoft/openvmm";
const string Label = "upstream";
const int MaxListed = 100; // GitHub allows 65,536 characters in an issue

string repo = Path.GetFullPath(
    Path.Combine(
        AppContext.GetData("EntryPointFileDirectoryPath") as string
            ?? throw new InvalidOperationException("Run this with dotnet run."),
        ".."
    )
);
bool post = false;
bool summary = false;
string? pinOverride = null;
string? vulns = null;
Queue<string> rest = new(args);
while (rest.TryDequeue(out string? arg))
{
    if (arg == "--post")
        post = true;
    else if (arg == "--summary")
        summary = true;
    else if (arg == "--pin" && rest.TryDequeue(out string? version))
        pinOverride = version;
    else if (arg == "--vulns" && rest.TryDequeue(out string? directory))
        vulns = directory;
    else
    {
        Console.Error.WriteLine(
            "usage: upstream [--summary] [--post] [--pin VERSION] [--vulns DIR]"
        );
        return 2;
    }
}

using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(10));
CancellationToken ct = timeout.Token;
using HttpClient http = new();
http.DefaultRequestHeaders.UserAgent.ParseAdd("upstream-check");

Version kernelPin = Version.Parse(pinOverride ?? ReadPin("kernel/VERSION", "version"));
string series = $"{kernelPin.Major}.{kernelPin.Minor}";
Version kernelNewest = await NewestKernelAsync();
List<Cve> cves = kernelNewest > kernelPin ? await ReadCvesAsync() : [];
Cve[] urgent = [.. cves.Where(cve => cve.Severe && cve.Network)];
Console.WriteLine(
    $"kernel {kernelPin}, newest {kernelNewest}: {cves.Count} CVEs fixed in our code, {urgent.Length} urgent"
);

List<Report> reports = [];
if (urgent.Length > 0)
    reports.Add(
        new(
            "kernel-security",
            $"Kernel security fixes: update to {kernelNewest}",
            $"""
            We ship kernel {kernelPin}. Newer {series} releases fix these CVEs, which are in code our kernel has, rated high or critical, and attackable over the network:

            {List(urgent)}

            Whether a VM is really exposed depends on how it is used. To review and update, run `/kernel-update` in Claude Code, or see "Changing openvmm or the kernel" in `docs/building.md`.
            """,
            [.. urgent.Select(cve => cve.Id)]
        )
    );

List<(string Id, string Severity, string Summary)> advisories = await ReadAdvisoriesAsync();
Console.WriteLine($"OpenVMM: {advisories.Count} security advisories");
if (advisories.Count > 0)
    reports.Add(
        new(
            "openvmm-security",
            "OpenVMM security advisory",
            $"""
            OpenVMM, which separates a VM from its host, has published these security advisories. We ship commit `{ReadPin(
                "third_party/openvmm/VERSION",
                "commit"
            )}`; check whether it has the fixes.

            {string.Join('\n', advisories.Select(a =>
                $"- [{a.Id}](https://github.com/microsoft/openvmm/security/advisories/{a.Id}) {a.Severity}: {Code(a.Summary)}"))}

            To review and update, run `/openvmm-update` in Claude Code.
            """,
            [.. advisories.Select(a => a.Id)]
        )
    );

if (summary && await SummaryAsync() is Report weekly)
    reports.Add(weekly);

foreach (Report report in reports)
{
    if (post)
        await PostAsync(report);
    else
        Console.WriteLine($"\n=== {report.Title}\n\n{report.Body}");
}
if (reports.Count == 0)
    Console.WriteLine("Nothing to report.");
return 0;

async Task<Version> NewestKernelAsync()
{
    using JsonDocument releases = JsonDocument.Parse(
        await http.GetStringAsync("https://www.kernel.org/releases.json", ct)
    );
    foreach (JsonElement release in releases.RootElement.GetProperty("releases").EnumerateArray())
    {
        string version = Text(release, "version");
        if (version.StartsWith($"{series}.", StringComparison.Ordinal))
            return Version.Parse(version);
    }
    throw new InvalidOperationException($"kernel.org no longer lists a {series} release.");
}

// The CVEs that a release after the pinned one fixes, in code that our kernels have.
async Task<List<Cve>> ReadCvesAsync()
{
    HashSet<string> compiled = ReadCompiledFiles();
    string clone = vulns ?? Directory.CreateTempSubdirectory("upstream-").FullName;
    try
    {
        if (vulns is null)
            await RunAsync("git", ["clone", "-q", "--bare", "--depth", "1", VulnsUrl, clone]);

        Dictionary<string, Version> fixedIn = await FindFixesAsync(clone);
        List<Cve> found = [];
        foreach ((string path, byte[] json) in await ReadBlobsAsync(clone, [.. fixedIn.Keys]))
        {
            Cve cve = ParseCve(Path.GetFileNameWithoutExtension(path), fixedIn[path], json);
            if (IsCompiled(cve.Files, compiled))
                found.Add(cve);
        }
        return
        [
            .. found
                .OrderByDescending(cve => cve.Severe)
                .ThenByDescending(cve => cve.Network)
                .ThenBy(cve => cve.Id, StringComparer.Ordinal),
        ];
    }
    finally
    {
        if (vulns is null)
            DeleteClone(clone);
    }
}

// The source files in the pinned x64 and arm64 kernels.
HashSet<string> ReadCompiledFiles()
{
    string id = $"{ReadPin("kernel/VERSION", "version")}-{ReadPin("kernel/VERSION", "build")}";
    return
    [
        .. new[] { "x86_64", "aarch64" }.SelectMany(arch =>
            File.ReadLines(Path.Combine(repo, "kernel/prebuilt", id, arch, "compiled-files.txt"))
        ),
    ];
}

// The CVE records in the clone whose fix is after the pin, as git object names, and the release that has the fix.
async Task<Dictionary<string, Version>> FindFixesAsync(string clone)
{
    // A .dyad file has a line for each fix: vulnerable version:commit:fixed version:commit
    string pattern = $":{Regex.Escape(series)}\\.[0-9]+:";
    byte[] lines = await RunAsync(
        "git",
        ["-C", clone, "grep", "-E", pattern, "HEAD", "--", "cve/published/*.dyad"]
    );
    MatchCollection fixes = Regex.Matches(
        Encoding.UTF8.GetString(lines),
        @"^HEAD:(.+)\.dyad:([\d.]+):[0-9a-f]+:([\d.]+):[0-9a-f]+\r?$",
        RegexOptions.Multiline
    );
    if (fixes.Count == 0)
        throw new InvalidOperationException(
            $"No CVE names a {series} fix: did the format of vulns.git change?"
        );
    Dictionary<string, Version> fixedIn = [];
    foreach (Match fix in fixes)
    {
        Version vulnerable =
            fix.Groups[2].Value == "0" ? new() : Version.Parse(fix.Groups[2].Value);
        Version version = Version.Parse(fix.Groups[3].Value);
        if (
            $"{version.Major}.{version.Minor}" == series
            && version > kernelPin
            && vulnerable <= kernelPin
        )
            fixedIn[$"HEAD:{fix.Groups[1].Value}.json"] = version;
    }
    return fixedIn;
}

// Shared headers are in every kernel, so they count only when a fix changes nothing else.
static bool IsCompiled(string[] files, HashSet<string> compiled)
{
    string[] sources = [.. files.Where(file => file.EndsWith(".c") || file.EndsWith(".S"))];
    if (sources.Length == 0)
        sources = files;
    return sources.Length == 0 || sources.Any(compiled.Contains);
}

static Cve ParseCve(string id, Version fixedIn, byte[] json)
{
    using JsonDocument document = JsonDocument.Parse(json);
    JsonElement cna = document.RootElement.GetProperty("containers").GetProperty("cna");
    HashSet<string> files = [];
    foreach (JsonElement affected in cna.GetProperty("affected").EnumerateArray())
        if (affected.TryGetProperty("programFiles", out JsonElement names))
            files.UnionWith(names.EnumerateArray().Select(name => name.GetString() ?? ""));

    string severity = "";
    bool network = false;
    if (cna.TryGetProperty("metrics", out JsonElement metrics))
        foreach (JsonElement metric in metrics.EnumerateArray())
        foreach (JsonProperty score in metric.EnumerateObject())
            if (
                score.Name.StartsWith("cvss", StringComparison.Ordinal)
                && Text(score.Value, "baseSeverity") is { Length: > 0 } rating
            )
            {
                severity = rating.ToUpperInvariant();
                network = Text(score.Value, "vectorString").Contains("/AV:N");
            }
    return new(id, fixedIn, Text(cna, "title"), severity, network, [.. files]);
}

async Task<List<(string Path, byte[] Content)>> ReadBlobsAsync(string clone, string[] paths)
{
    if (paths.Length == 0)
        return [];
    byte[] output = await RunAsync(
        "git",
        ["-C", clone, "cat-file", "--batch"],
        input: string.Join('\n', paths) + "\n"
    );
    // Each blob: "<id> blob <size>\n", the content, "\n"
    List<(string, byte[])> blobs = [];
    int position = 0;
    foreach (string path in paths)
    {
        int end = Array.IndexOf(output, (byte)'\n', position);
        string header = Encoding.ASCII.GetString(output, position, end - position);
        if (header.Split(' ') is not [_, "blob", string size])
            throw new InvalidOperationException($"{path}: git cat-file said '{header}'.");
        int start = end + 1;
        position = start + int.Parse(size);
        blobs.Add((path, output[start..position]));
        position++;
    }
    return blobs;
}

async Task<List<(string Id, string Severity, string Summary)>> ReadAdvisoriesAsync()
{
    const string Endpoint = $"{OpenVmm}/security-advisories?per_page=100";
    string json;
    try
    {
        json = await GhAsync(["api", Endpoint]);
    }
    catch (InvalidOperationException e)
    {
        // They are public, but the token of a workflow may not cover another repository's advisories.
        Console.WriteLine($"{e.Message}\nReading the advisories without a token.");
        json = await http.GetStringAsync($"https://api.github.com/{Endpoint}", ct);
    }
    using JsonDocument document = JsonDocument.Parse(json);
    return
    [
        .. document
            .RootElement.EnumerateArray()
            .Select(a => (Text(a, "ghsa_id"), Text(a, "severity"), Text(a, "summary"))),
    ];
}

async Task<Report?> SummaryAsync()
{
    string commit = ReadPin("third_party/openvmm/VERSION", "commit");
    DateTimeOffset date = DateTimeOffset.Parse(ReadPin("third_party/openvmm/VERSION", "date"));
    using JsonDocument compare = JsonDocument.Parse(
        await GhAsync(["api", $"{OpenVmm}/compare/{commit}...main?per_page=1"])
    );
    using JsonDocument releases = JsonDocument.Parse(
        await GhAsync(["api", $"{OpenVmm}/releases?per_page=10"])
    );
    string[] newReleases =
    [
        .. releases
            .RootElement.EnumerateArray()
            .Where(release => release.GetProperty("published_at").GetDateTimeOffset() > date)
            .Select(release => Text(release, "tag_name")),
    ];

    // New commits alone don't count: there are some nearly every day.
    List<string> news = [.. newReleases];
    if (kernelNewest > kernelPin)
        news.Insert(0, $"kernel-{kernelNewest}");
    if (news.Count == 0)
        return null;

    Cve[] rated = [.. cves.Where(cve => cve.Severe)];
    Cve[] others = [.. cves.Except(rated)];
    string kernel =
        kernelNewest == kernelPin
            ? $"We ship {kernelPin}, the newest {series} release."
            : $"""
                We ship {kernelPin}; {kernelNewest} is out. The releases in between fix {cves.Count} CVEs in code our kernel has.

                Rated high or critical ({rated.Length}):

                {List(rated)}

                <details><summary>Rated lower or not rated ({others.Length})</summary>

                {List(others)}

                </details>

                To review and update, run `/kernel-update` in Claude Code.
                """;
    return new(
        "summary",
        "Newer kernel or OpenVMM version",
        $"""
        ## Kernel

        {kernel}

        ## OpenVMM

        We ship commit `{commit}`, which is {compare
            .RootElement.GetProperty("ahead_by")
            .GetInt32()} commits behind `main`. Releases since then: {(
            newReleases.Length == 0 ? "none" : string.Join(", ", newReleases.Select(Code))
        )}.

        To review and update, run `/openvmm-update` in Claude Code.
        """,
        [.. news]
    );
}

// One open issue for each kind of report. The marker in its body lists what it reports, so nothing is reported twice, not
// even after someone closed the issue.
async Task PostAsync(Report report)
{
    await GhAsync([
        "label",
        "create",
        Label,
        "--force",
        "--description",
        "Newer kernel or OpenVMM",
    ]);
    string[] list = ["issue", "list", "--label", Label, "--state", "all", "--limit", "1000"];
    using JsonDocument issues = JsonDocument.Parse(
        await GhAsync([.. list, "--json", "number,state,body"])
    );
    HashSet<string> known = [];
    int? open = null;
    foreach (JsonElement issue in issues.RootElement.EnumerateArray())
    {
        Match marker = Regex.Match(
            Text(issue, "body"),
            $"<!-- {Regex.Escape(report.Kind)}:([^>]*) -->"
        );
        if (!marker.Success)
            continue;
        known.UnionWith(marker.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (Text(issue, "state") == "OPEN")
            open ??= issue.GetProperty("number").GetInt32();
    }

    string[] news = [.. report.Items.Except(known)];
    if (news.Length == 0)
    {
        Console.WriteLine($"{report.Title}: already reported");
        return;
    }
    string body = $"{report.Body}\n\n<!-- {report.Kind}: {string.Join(' ', report.Items)} -->\n";
    if (open is int number)
    {
        await GhAsync(
            ["issue", "edit", $"{number}", "--title", report.Title, "--body-file", "-"],
            input: body
        );
        // Editing an issue notifies nobody; a comment does.
        await GhAsync(
            ["issue", "comment", $"{number}", "--body-file", "-"],
            input: $"Updated. New: {string.Join(", ", news)}"
        );
        Console.WriteLine($"{report.Title}: updated issue {number}");
    }
    else
    {
        string url = await GhAsync(
            ["issue", "create", "--title", report.Title, "--label", Label, "--body-file", "-"],
            input: body
        );
        Console.WriteLine($"{report.Title}: {url.Trim()}");
    }
}

static string List(Cve[] cves)
{
    if (cves.Length == 0)
        return "None.";
    IEnumerable<string> lines = cves.Take(MaxListed)
        .Select(cve =>
            $"- [{cve.Id}](https://www.cve.org/CVERecord?id={cve.Id}) {(
                cve.Severity.Length == 0 ? "not rated"
                : cve.Network ? $"{cve.Severity}, network"
                : cve.Severity
            )}, fixed in {cve.FixedIn}: {Code(cve.Title)}"
        );
    if (cves.Length > MaxListed)
        lines = lines.Append($"- and {cves.Length - MaxListed} more");
    return string.Join('\n', lines);
}

// Text from upstream goes in code spans, so it can't mention people or add markup.
static string Code(string text) => $"`{Regex.Replace(text, @"[`\s]+", " ").Trim()}`";

static string Text(JsonElement element, string property) =>
    element.TryGetProperty(property, out JsonElement value) ? value.GetString() ?? "" : "";

string ReadPin(string file, string key) =>
    File.ReadLines(Path.Combine(repo, file))
        .FirstOrDefault(line => line.StartsWith($"{key}=", StringComparison.Ordinal))
        ?[(key.Length + 1)..].Trim()
    ?? throw new InvalidOperationException($"{file} has no {key}=.");

async Task<string> GhAsync(string[] arguments, string input = "") =>
    Encoding.UTF8.GetString(await RunAsync("gh", arguments, input));

async Task<byte[]> RunAsync(string program, string[] arguments, string input = "")
{
    ProcessStartInfo info = new(program, arguments)
    {
        WorkingDirectory = repo,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    using Process process = Process.Start(info)
        ?? throw new InvalidOperationException($"{program} did not start.");
    try
    {
        using MemoryStream output = new();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(output, ct);
        Task<string> errors = process.StandardError.ReadToEndAsync(ct);
        await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(input), ct);
        process.StandardInput.Close();
        await Task.WhenAll(copy, errors);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{program} {arguments[0]} failed (exit code {process.ExitCode}): {(await errors).Trim()}"
            );
        return output.ToArray();
    }
    catch (OperationCanceledException)
    {
        process.Kill(entireProcessTree: true);
        throw;
    }
}

// Git marks its object files read-only, which stops Directory.Delete on Windows.
static void DeleteClone(string directory)
{
    foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        File.SetAttributes(file, FileAttributes.Normal);
    Directory.Delete(directory, recursive: true);
}

/// <summary>A CVE that a newer kernel fixes. Severity is empty when it isn't rated.</summary>
internal sealed record Cve(
    string Id,
    Version FixedIn,
    string Title,
    string Severity,
    bool Network,
    string[] Files
)
{
    public bool Severe => Severity is "HIGH" or "CRITICAL";
}

/// <summary>An issue to open or update. Items are what it reports, such as CVE numbers.</summary>
internal sealed record Report(string Kind, string Title, string Body, string[] Items);
