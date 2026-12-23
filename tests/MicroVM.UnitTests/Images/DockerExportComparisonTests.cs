using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;

namespace MicroVM.UnitTests.Images;

/// <summary>
/// Our flattened tree must match `docker export` of the same image digest. Needs Docker and network access,
/// so it is tagged Category=Docker and skips when Docker isn't running or can't run Linux images.
/// </summary>
[Trait("Category", "Docker")]
public class DockerExportComparisonTests
{
    internal sealed record Rec(string Type, int Mode, int Uid, int Gid, string? Link, string? Hash);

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
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (!await DockerRunsLinuxAsync(ct))
            Assert.Skip("Docker is not running, or runs Windows containers only.");

        BlobStore store = new(Path.Combine(Path.GetTempPath(), "microvm-test-cache"));
        ImageLimits limits = new();
        ImageName name = ImageName.Parse(reference);
        ResolvedImage image = await new RegistryClient(
            RegistrySession.Shared,
            store,
            limits
        ).PullAsync(name, HostPlatform.Current, ct);
        using LayerTars layers = await new LayerStore(store).PrepareAsync(image, limits, ct);
        Flattener flat = await Flattener.BuildAsync(layers, limits, ct);
        HashingWriter ours = new();
        await flat.WriteAsync(ours, ct);

        string pinned = $"{name.Registry}/{name.Repository}@{image.Id}";
        await DockerAsync(ct, "pull", "-q", "--platform", DockerPlatform, pinned);
        string id = (
            await DockerAsync(ct, "create", "--platform", DockerPlatform, pinned, "/nonexistent")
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

        Dictionary<string, Rec> oursF = ours.Records.Where(kv => !Ignored(kv.Key)).ToDictionary();
        Dictionary<string, Rec> theirsF = theirs.Where(kv => !Ignored(kv.Key)).ToDictionary();
        List<string> problems = [];
        foreach (string p in theirsF.Keys.Except(oursF.Keys))
            problems.Add($"missing from ours: {p}");
        foreach (string p in oursF.Keys.Except(theirsF.Keys))
            problems.Add($"extra in ours: {p}");
        foreach ((string p, Rec r) in oursF)
            if (theirsF.TryGetValue(p, out Rec? t) && t != r)
                problems.Add($"differs: {p}: ours {r}, docker {t}");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{reference} {image.Id}: {image.DiffIds.Count} layers; compared {oursF.Count} entries "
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
        ProcessStartInfo psi = new("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("export");
        psi.ArgumentList.Add(id);
        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        Dictionary<string, Rec> result = new(StringComparer.Ordinal);
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        await using (TarReader tar = new(p.StandardOutput.BaseStream))
        {
            TarEntry? e;
            while ((e = await tar.GetNextEntryAsync(copyData: false, ct)) is not null)
            {
                string path = string.Join('/', Flattener.SplitPath(e.Name, 0));
                if (path.Length == 0)
                    continue;
                int mode = (int)e.Mode & 0xFFF;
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

    static async Task<string> HashAsync(Stream? s, CancellationToken ct) =>
        s is null
            ? Convert.ToHexStringLower(SHA256.HashData([]))
            : Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));

    internal sealed class HashingWriter : IRootfsWriter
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
    /// <summary>For <c>docker --platform</c>: the host's architecture, as in the images we pull.</summary>
    internal static string DockerPlatform => $"linux/{HostPlatform.Current.Architecture}";

    internal static async Task<bool> DockerRunsLinuxAsync(CancellationToken ct)
    {
        try
        {
            string osType = await DockerAsync(ct, "info", "--format", "{{.OSType}}");
            return osType.Trim() == "linux";
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    internal static async Task<string> DockerAsync(CancellationToken ct, params string[] args)
    {
        ProcessStartInfo psi = new("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start {psi.FileName}.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"docker {string.Join(' ', args)} failed: {await stderr}"
            );
        return await stdout;
    }
}
