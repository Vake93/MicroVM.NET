using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using MicroVM.Images;

namespace MicroVM.UnitTests.Images;

/// <summary>
/// M1: our flattened tree must match `docker export` of the same image digest. Needs Docker and network access,
/// so it is tagged Category=Docker and skips when Docker isn't running or can't run Linux images.
/// </summary>
[Trait("Category", "Docker")]
public class DockerExportComparisonTests
{
    sealed record Rec(string Type, int Mode, int Uid, int Gid, string? Link, string? Hash);

    // Files and mount points Docker creates in every container.
    static readonly HashSet<string> Injected = new(StringComparer.Ordinal)
    {
        ".dockerenv",
        "etc/hostname",
        "etc/hosts",
        "etc/resolv.conf",
        "etc/mtab",
        "dev",
        "proc",
        "sys",
    };

    static bool Ignored(string path) =>
        Injected.Contains(path)
        || path.StartsWith("dev/", StringComparison.Ordinal)
        || path.StartsWith("proc/", StringComparison.Ordinal)
        || path.StartsWith("sys/", StringComparison.Ordinal);

    [Theory]
    [InlineData("alpine")]
    [InlineData("debian:stable-slim")]
    [InlineData("nginx:alpine")]
    public async Task FlatteningMatchesDockerExport(string reference)
    {
        var ct = TestContext.Current.CancellationToken;
        if (!await DockerRunsLinuxAsync(ct))
            Assert.Skip("Docker is not running, or runs Windows containers only.");

        var store = new BlobStore(Path.Combine(Path.GetTempPath(), "microvm-test-cache"));
        var limits = new ImageLimits();
        using var http = RegistryClient.CreateHttpClient();
        var name = ImageName.Parse(reference);
        var image = await new RegistryClient(http, store, limits).PullAsync(
            name,
            HostPlatform.Current,
            ct
        );
        var layers = await new LayerStore(store).PrepareAsync(image, limits, ct);
        var flat = await Flattener.BuildAsync(layers, ct);
        var ours = new HashingWriter();
        await flat.WriteAsync(ours, ct);

        var pinned = $"{name.Registry}/{name.Repository}@{image.Id}";
        await DockerAsync(ct, "pull", "-q", "--platform", "linux/amd64", pinned);
        var id = (
            await DockerAsync(ct, "create", "--platform", "linux/amd64", pinned, "/nonexistent")
        ).Trim();
        Dictionary<string, Rec> theirs;
        try
        {
            theirs = await ExportAsync(id, ct);
        }
        finally
        {
            await DockerAsync(ct, "rm", id);
        }

        var oursF = ours.Records.Where(kv => !Ignored(kv.Key)).ToDictionary();
        var theirsF = theirs.Where(kv => !Ignored(kv.Key)).ToDictionary();
        var problems = new List<string>();
        foreach (var p in theirsF.Keys.Except(oursF.Keys))
            problems.Add($"missing from ours: {p}");
        foreach (var p in oursF.Keys.Except(theirsF.Keys))
            problems.Add($"extra in ours: {p}");
        foreach (var (p, r) in oursF)
            if (theirsF.TryGetValue(p, out var t) && t != r)
                problems.Add($"differs: {p}: ours {r}, docker {t}");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{reference} {image.Id}: {image.Layers.Count} layers; compared {oursF.Count} entries "
                + $"({oursF.Values.Count(r => r.Type == "file")} files, {oursF.Values.Count(r => r.Type == "symlink")} symlinks, "
                + $"{oursF.Values.Count(r => r.Type == "dir")} dirs); ignored {ours.Records.Count - oursF.Count} ours / {theirs.Count - theirsF.Count} docker"
        );
        Assert.True(
            problems.Count == 0,
            $"{reference} ({image.Id}, {oursF.Count} entries): {problems.Count} differences:\n"
                + string.Join("\n", problems.Take(40))
        );
        Assert.True(oursF.Count > 50, $"suspiciously few entries: {oursF.Count}");
    }

    static async Task<Dictionary<string, Rec>> ExportAsync(string id, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("export");
        psi.ArgumentList.Add(id);
        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        var stderr = p.StandardError.ReadToEndAsync(ct);
        var result = new Dictionary<string, Rec>(StringComparer.Ordinal);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var tar = new TarReader(p.StandardOutput.BaseStream))
        {
            TarEntry? e;
            while ((e = await tar.GetNextEntryAsync(copyData: false, ct)) is not null)
            {
                var path = string.Join('/', Flattener.SplitPath(e.Name, 0));
                if (path.Length == 0)
                    continue;
                var mode = (int)e.Mode & 0xFFF;
                Rec rec = e.EntryType switch
                {
                    TarEntryType.Directory => new("dir", mode, e.Uid, e.Gid, null, null),
                    TarEntryType.SymbolicLink => new(
                        "symlink",
                        mode,
                        e.Uid,
                        e.Gid,
                        e.LinkName,
                        null
                    ),
                    TarEntryType.HardLink => result[
                        string.Join('/', Flattener.SplitPath(e.LinkName, 0))
                    ],
                    TarEntryType.RegularFile or TarEntryType.V7RegularFile => new(
                        "file",
                        mode,
                        e.Uid,
                        e.Gid,
                        null,
                        await HashAsync(e.DataStream, ct)
                    ),
                    TarEntryType.CharacterDevice => new("char", mode, e.Uid, e.Gid, null, null),
                    TarEntryType.BlockDevice => new("block", mode, e.Uid, e.Gid, null, null),
                    TarEntryType.Fifo => new("fifo", mode, e.Uid, e.Gid, null, null),
                    _ => new(e.EntryType.ToString(), mode, e.Uid, e.Gid, null, null),
                };
                result[path] = rec;
            }
        }
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"docker export failed: {await stderr}");
        return result;
    }

    static async Task<string?> HashAsync(Stream? s, CancellationToken ct) =>
        s is null
            ? Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty))
            : Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));

    sealed class HashingWriter : IRootfsWriter
    {
        public Dictionary<string, Rec> Records { get; } = new(StringComparer.Ordinal);

        public void AddRoot(Inode meta) { }

        public void AddDirectory(string path, Inode m) =>
            Records[path] = new("dir", m.Mode, m.Uid, m.Gid, null, null);

        public void AddSymlink(string path, Inode m) =>
            Records[path] = new("symlink", m.Mode, m.Uid, m.Gid, m.LinkTarget, null);

        public void AddSpecial(string path, Inode m) =>
            Records[path] = new(
                m.Kind switch
                {
                    NodeKind.CharDevice => "char",
                    NodeKind.BlockDevice => "block",
                    _ => "fifo",
                },
                m.Mode,
                m.Uid,
                m.Gid,
                null,
                null
            );

        public async Task AddFileAsync(
            string path,
            Inode m,
            Stream content,
            CancellationToken ct
        ) => Records[path] = new("file", m.Mode, m.Uid, m.Gid, null, await HashAsync(content, ct));

        public void AddHardLink(string path, string existingPath, Inode m) =>
            Records[path] = Records[existingPath];
    }

    // Hosted Windows runners have Docker in Windows-container mode, which can't pull Linux images.
    static async Task<bool> DockerRunsLinuxAsync(CancellationToken ct)
    {
        try
        {
            var osType = await DockerAsync(ct, "info", "--format", "{{.OSType}}");
            return osType.Trim() == "linux";
        }
        catch (Exception e)
            when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    static async Task<string> DockerAsync(CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"docker {string.Join(' ', args)} failed: {await stderr}"
            );
        return await stdout;
    }
}
