using System.Diagnostics;

namespace MicroVM.UnitTests.Images;

/// <summary>
/// Our flattened tree must match `docker export` of the same image digest. Needs Docker and network access,
/// so it is tagged Category=Docker and skips when Docker isn't running or can't run Linux images.
/// </summary>
[Trait("Category", "Docker")]
public class DockerExportComparisonTests
{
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
        await Docker.SkipUnlessLinuxAsync(ct);

        (ResolvedImage image, LayerTars layers, Flattener flat) = await Docker.PullAndFlattenAsync(
            reference,
            ct
        );
        using LayerTars layersScope = layers;
        HashingWriter ours = new();
        await flat.WriteAsync(ours, ct);

        ImageName name = ImageName.Parse(reference);
        string pinned = $"{name.Registry}/{name.Repository}@{image.Id}";
        await Docker.RunAsync(ct, "pull", "-q", "--platform", Docker.Platform, pinned);
        string id = (
            await Docker.RunAsync(
                ct,
                "create",
                "--platform",
                Docker.Platform,
                pinned,
                "/nonexistent"
            )
        ).Trim();
        Dictionary<string, Rec> theirs;
        try
        {
            theirs = await ExportAsync(id, ct);
        }
        finally
        {
            await Docker.RunAsync(ct, "rm", id);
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
                        await HashingWriter.HashAsync(e.DataStream, ct)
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
}
