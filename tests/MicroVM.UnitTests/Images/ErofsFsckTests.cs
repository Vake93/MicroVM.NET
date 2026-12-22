using System.Globalization;
using Rec = MicroVM.UnitTests.Images.DockerExportComparisonTests.Rec;

namespace MicroVM.UnitTests.Images;

/// <summary>
/// M5: our EROFS images pass erofs-utils' <c>fsck.erofs</c>, and what it extracts matches the flattened tree. Runs
/// erofs-utils in a Linux container, so it is tagged Category=Docker and skips without Docker for Linux.
/// </summary>
[Trait("Category", "Docker")]
public class ErofsFsckTests
{
    const string Tools = "alpine:3.22";

    [Theory]
    [InlineData("alpine")]
    [InlineData("debian:stable-slim")]
    [InlineData("nginx:alpine")]
    public async Task RegistryImagePassesFsckAndExtractsAsFlattened(string reference)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (!await DockerExportComparisonTests.DockerRunsLinuxAsync(ct))
            Assert.Skip("Docker is not running, or runs Windows containers only.");

        BlobStore store = new(Path.Combine(Path.GetTempPath(), "microvm-test-cache"));
        ImageLimits limits = new();
        using HttpClient http = RegistryClient.CreateHttpClient();
        ResolvedImage image = await new RegistryClient(http, store, limits).PullAsync(
            ImageName.Parse(reference),
            HostPlatform.Current,
            ct
        );
        IReadOnlyList<string> layers = await new LayerStore(store).PrepareAsync(image, limits, ct);
        Flattener flat = await Flattener.BuildAsync(layers, ct);
        DockerExportComparisonTests.HashingWriter expected = new();
        await flat.WriteAsync(expected, ct);

        string dir = Directory.CreateTempSubdirectory("microvm-erofs-").FullName;
        try
        {
            await using (FileStream file = File.Create(Path.Combine(dir, "x.img")))
            {
                ErofsWriter writer = new(file);
                await flat.WriteAsync(writer, ct);
                await writer.FinishAsync(ct);
            }
            string output = await FsckAndListAsync(dir, ct);
            Compare(reference, expected.Records, ParseListing(output));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// fsck.erofs 1.8.6 doesn't restore xattrs when extracting, not even from images mkfs.erofs made, so this
    /// compares with mkfs.erofs instead: the same file with the same capability, set by setcap, gets the same xattr
    /// area. The kernel reading it is tested in the VM (ping as a non-root user).
    /// </summary>
    [Fact]
    public async Task FileCapabilitiesPassFsckAndMatchMkfs()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        if (!await DockerExportComparisonTests.DockerRunsLinuxAsync(ct))
            Assert.Skip("Docker is not running, or runs Windows containers only.");

        // cap_net_raw+ep as setcap writes it: vfs_cap_data revision 2.
        byte[] cap =
        [
            0x01,
            0x00,
            0x00,
            0x02,
            0x00,
            0x20,
            0x00,
            0x00,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
        ];
        byte[] tar = new TarFixture()
            .Dir("bin/")
            .FileWithXattrs("bin/ping", new byte[9000], ("security.capability", cap))
            .Bytes();
        Flattener flat = await Flattener.BuildAsync([new MemoryStream(tar)], ct);
        string dir = Directory.CreateTempSubdirectory("microvm-erofs-").FullName;
        try
        {
            await using (FileStream file = File.Create(Path.Combine(dir, "x.img")))
            {
                ErofsWriter writer = new(file);
                await flat.WriteAsync(writer, _ => new MemoryStream(tar), ct);
                await writer.FinishAsync(ct);
            }
            string script =
                "set -e; apk add -q --no-cache erofs-utils libcap >/dev/null; "
                + "fsck.erofs /img/x.img >&2; "
                + "mkdir -p /src/bin; head -c 9000 /dev/zero > /src/bin/ping; chmod 755 /src/bin/ping; "
                + "setcap cap_net_raw+ep /src/bin/ping; mkfs.erofs /m.img /src >/dev/null; "
                + "echo ours; dump.erofs --path=/bin/ping /img/x.img | grep -i xattr; "
                + "echo mkfs; dump.erofs --path=/bin/ping /m.img | grep -i xattr";
            string output = (
                await DockerExportComparisonTests.DockerAsync(
                    ct,
                    "run",
                    "--rm",
                    "--platform",
                    "linux/amd64",
                    "-v",
                    $"{dir}:/img:ro",
                    Tools,
                    "sh",
                    "-c",
                    script
                )
            ).Replace("\r", "");
            string[] halves = output.Split("mkfs\n");
            string ours = halves[0].Replace("ours\n", "").Trim();
            Assert.Contains("Xattr size: 48", ours); // header 12 + entry 4 + "capability" 10 + value 20, aligned
            Assert.Equal(halves[1].Trim(), ours);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// fsck.erofs the image, extract it (as root, so owners and modes are kept), then list every entry and hash
    /// every file.
    /// </summary>
    static Task<string> FsckAndListAsync(string dir, CancellationToken ct)
    {
        string script =
            "set -e; apk add -q --no-cache erofs-utils findutils coreutils >/dev/null; "
            + "fsck.erofs /img/x.img >&2; "
            + "fsck.erofs --extract=/x /img/x.img >&2; "
            + "cd /x; find . -mindepth 1 -printf '%P\\t%y\\t%m\\t%U\\t%G\\t%l\\n'; echo '--'; "
            + "find . -type f -print0 | xargs -0r sha256sum";
        return DockerExportComparisonTests.DockerAsync(
            ct,
            "run",
            "--rm",
            "--platform",
            "linux/amd64",
            "-v",
            $"{dir}:/img:ro",
            Tools,
            "sh",
            "-c",
            script
        );
    }

    static Dictionary<string, Rec> ParseListing(string output)
    {
        string[] parts = output.Replace("\r", "").Split("\n--\n");
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        foreach (string line in parts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int space = line.IndexOf("  ", StringComparison.Ordinal);
            hashes[line[(space + 2)..].TrimStart('.', '/')] = line[..space];
        }
        Dictionary<string, Rec> result = new(StringComparer.Ordinal);
        foreach (string line in parts[0].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = line.Split('\t');
            string type = f[1] switch
            {
                "f" => "file",
                "d" => "dir",
                "l" => "symlink",
                "c" => "char",
                "b" => "block",
                "p" => "fifo",
                string other => other,
            };
            result[f[0]] = new Rec(
                type,
                Convert.ToInt32(f[2], 8),
                int.Parse(f[3], CultureInfo.InvariantCulture),
                int.Parse(f[4], CultureInfo.InvariantCulture),
                type == "symlink" ? f[5] : null,
                type == "file" ? hashes[f[0]] : null
            );
        }
        return result;
    }

    static void Compare(
        string what,
        Dictionary<string, Rec> expected,
        Dictionary<string, Rec> extracted
    )
    {
        List<string> problems = [];
        foreach (string p in expected.Keys.Except(extracted.Keys))
            problems.Add($"missing: {p}");
        foreach (string p in extracted.Keys.Except(expected.Keys))
            problems.Add($"extra: {p}");
        foreach ((string p, Rec want) in expected)
        {
            if (!extracted.TryGetValue(p, out Rec? got))
                continue;
            // Linux can't set a symlink's mode; extracted symlinks are always 0777.
            Rec w = want.Type == "symlink" ? want with { Mode = got.Mode } : want;
            if (w != got)
                problems.Add($"differs: {p}: expected {w}, extracted {got}");
        }
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{what}: compared {expected.Count} entries"
        );
        Assert.True(
            problems.Count == 0,
            $"{what}: {problems.Count} differences:\n" + string.Join("\n", problems.Take(40))
        );
        Assert.True(expected.Count > 50, $"suspiciously few entries: {expected.Count}");
    }
}
