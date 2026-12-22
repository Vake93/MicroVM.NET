using System.Formats.Tar;
using MicroVM.Images;
using MicroVM.Tests;

namespace MicroVM.VmTests;

/// <summary>M5: the image on a read-only EROFS disk under a tmpfs overlay (SPEC D8, section 13).</summary>
[Trait("Category", "Vm")]
public class ErofsTests
{
    static CancellationToken Timeout(int minutes = 5) =>
        VmTest.Timeout(TimeSpan.FromMinutes(minutes));

    static ITestOutputHelper? Log => TestContext.Current.TestOutputHelper;

    [Fact]
    public async Task RootIsAWritableOverlayOnAReadOnlyErofsDisk()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = [],
                Network = null,
            },
            ct
        );
        ExecResult mounts = await vm.ExecAsync(["cat", "/proc/mounts"], ct);
        Assert.Contains("overlay / overlay ", mounts.StdOut);
        // Writes land in the tmpfs layer, including changes to files from the image.
        ExecResult write = await vm.ExecAsync(
            [
                "sh",
                "-c",
                "echo new > /etc/new && echo changed >> /etc/os-release && rm /bin/ls && cat /etc/new && tail -1 /etc/os-release && ! test -e /bin/ls",
            ],
            ct
        );
        Assert.Equal(new ExecResult(0, "new\nchanged\n", ""), write);
    }

    /// <summary>M5 box 1: the EROFS boot shows the same tree as the initramfs boot of M1.</summary>
    [Theory]
    [InlineData("alpine")]
    [InlineData("debian:stable-slim")]
    [InlineData("nginx:alpine")]
    public async Task ContentMatchesTheInitramfsBoot(string image)
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(10);
        Dictionary<string, string> initramfs = await ListAsync(image, RootfsFormat.Initramfs, ct);
        Dictionary<string, string> erofs = await ListAsync(image, RootfsFormat.Erofs, ct);

        List<string> problems = [];
        foreach (string p in initramfs.Keys.Except(erofs.Keys))
            problems.Add($"missing with EROFS: {p}");
        foreach (string p in erofs.Keys.Except(initramfs.Keys))
            problems.Add($"extra with EROFS: {p}");
        foreach ((string p, string want) in initramfs)
            if (erofs.TryGetValue(p, out string? got) && got != want)
                problems.Add($"differs: {p}: initramfs {want}, EROFS {got}");
        Log?.WriteLine(
            $"{image}: compared {initramfs.Count} entries ({initramfs.Values.Count(v => v.StartsWith("file", StringComparison.Ordinal))} files)"
        );
        Assert.True(
            problems.Count == 0,
            $"{image}: {problems.Count} differences:\n" + string.Join("\n", problems.Take(40))
        );
        Assert.True(initramfs.Count > 50, $"suspiciously few entries: {initramfs.Count}");
    }

    // Written by the agent at start in both modes (SPEC section 9), like the files Docker injects.
    static readonly HashSet<string> AgentWrites =
    [
        "/etc/hosts",
        "/etc/hostname",
        "/etc/resolv.conf",
    ];

    // The agent mounts proc, sysfs, devtmpfs and tmpfs here (SPEC section 8); find -xdev lists only the mount point.
    static readonly HashSet<string> MountPoints = ["/proc", "/sys", "/dev", "/tmp"];

    /// <summary>
    /// Every path on the root file system (not the proc, sys, dev or tmp mounts) with type, mode, owner, mtime, and
    /// for files size, link count and SHA-256; symlinks with their target. Directory sizes and link counts depend on
    /// the file system, so they are left out.
    /// </summary>
    static async Task<Dictionary<string, string>> ListAsync(
        string image,
        RootfsFormat format,
        CancellationToken ct
    )
    {
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = image,
                Command = [],
                Network = null,
                Rootfs = format,
            },
            ct
        );
        const string script =
            "find / -xdev -exec stat -c '%n|%f|%u|%g|%Y|%s|%h' {} + ; echo '--'; "
            + "find / -xdev -type f -exec sha256sum {} + ; echo '--'; "
            + "find / -xdev -type l -exec stat -c '%n|%N' {} +";
        ExecResult r = await vm.ExecAsync(["sh", "-c", script], ct);
        Assert.True(r.ExitCode == 0, $"{format}: {r.StdErr}");
        string[] parts = r.StdOut.Split("\n--\n");
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        foreach (string line in parts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            hashes[line[(line.IndexOf("  ", StringComparison.Ordinal) + 2)..]] = line[..64];
        Dictionary<string, string> links = new(StringComparer.Ordinal);
        foreach (string line in parts[2].Split('\n', StringSplitOptions.RemoveEmptyEntries))
            links[line[..line.IndexOf('|', StringComparison.Ordinal)]] = line;

        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach (string line in parts[0].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = line.Split('|');
            string path = f[0];
            if (AgentWrites.Contains(path))
                continue;
            int mode = Convert.ToInt32(f[1], 16);
            string type = (mode & 0xF000) switch
            {
                0x4000 => "dir",
                0x8000 => "file",
                0xA000 => "symlink",
                _ => $"type{mode & 0xF000:x}",
            };
            // The agent rewrites files in /etc, which changes its mtime in both modes. On a mount point, stat shows
            // the mounted file system's root, made at boot.
            string mtime = path == "/etc" || MountPoints.Contains(path) ? "" : f[4];
            string perms = Convert.ToString(mode & 0xFFF, 8);
            result[path] = type switch
            {
                "dir" => $"dir {perms} {f[2]}:{f[3]} {mtime}",
                "file" =>
                    $"file {perms} {f[2]}:{f[3]} {mtime} size={f[5]} links={f[6]} {hashes[path]}",
                "symlink" => $"symlink {f[2]}:{f[3]} {mtime} {links[path]}",
                _ => $"{type} {perms} {f[2]}:{f[3]} {mtime}",
            };
        }
        return result;
    }

    /// <summary>
    /// M5 box 2. A copy of busybox with cap_net_raw in its security.capability xattr pings as user nobody; the
    /// image's own ping, without the capability, does not.
    /// </summary>
    [Fact]
    public async Task PingWorksForANonRootUserThroughAFileCapability()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(10);
        (IReadOnlyList<string> layers, IReadOnlyList<string> env) = await TestImages.AlpineAsync(
            ct
        );
        byte[] busybox = await TestImages.ReadFileAsync(layers, "bin/busybox", ct);
        // vfs_cap_data revision 2, effective, permitted = cap_net_raw (13): what `setcap cap_net_raw+ep` writes.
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
        string dir = Directory.CreateTempSubdirectory("microvm-cap-").FullName;
        string? configHex = null;
        string? layerHex = null;
        try
        {
            string capLayer = Path.Combine(dir, "cap.tar");
            await using (FileStream f = File.Create(capLayer))
            {
                RawTar.WriteFile(
                    f,
                    "usr/local/bin/ping",
                    busybox,
                    0x1ED,
                    [("security.capability", cap)]
                );
                RawTar.WriteEnd(f);
            }
            layerHex = await TestImages.HashFileAsync(capLayer, ct);
            string archive = Path.Combine(dir, "image.tar");
            configHex = await TestImages.WriteArchiveAsync(archive, [.. layers, capLayer], env, ct);

            await using LinuxVm vm = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = ImageRef.FromArchive(archive),
                    Command = [],
                    Network = null,
                },
                ct
            );
            ExecResult withCap = await vm.ExecAsync(
                new ExecOptions
                {
                    Command = ["/usr/local/bin/ping", "-c", "1", "-W", "5", "127.0.0.1"],
                    User = "nobody",
                },
                ct
            );
            Log?.WriteLine($"with the capability: {withCap}");
            Assert.True(withCap.ExitCode == 0, withCap.ToString());
            Assert.Contains("1 packets received", withCap.StdOut);

            ExecResult without = await vm.ExecAsync(
                new ExecOptions
                {
                    Command = ["/bin/ping", "-c", "1", "-W", "5", "127.0.0.1"],
                    User = "nobody",
                },
                ct
            );
            Log?.WriteLine($"without: {without}");
            Assert.NotEqual(0, without.ExitCode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            TestImages.Forget([.. new[] { configHex, layerHex }.OfType<string>()]);
        }
    }

    /// <summary>M5 box 3. The image stays on the disk, so a VM with 512 MB of memory reads a 1 GiB file from it.</summary>
    [Fact]
    public async Task AGigabyteImageStartsWith512MbOfMemory()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(20);
        (IReadOnlyList<string> layers, IReadOnlyList<string> env) = await TestImages.AlpineAsync(
            ct
        );
        string dir = Directory.CreateTempSubdirectory("microvm-big-").FullName;
        string? configHex = null;
        string? layerHex = null;
        try
        {
            // 1 GiB of a repeated random MiB: not compressible by accident, and cheap to hash on both sides.
            const long size = 1L << 30;
            byte[] block = new byte[1 << 20];
            new Random(5).NextBytes(block);
            string bigLayer = Path.Combine(dir, "big.tar");
            string expected;
            await using (FileStream f = File.Create(bigLayer))
            await using (TarWriter tar = new(f, TarEntryFormat.Pax))
            {
                RepeatingStream content = new(block, size);
                await tar.WriteEntryAsync(
                    new PaxTarEntry(TarEntryType.RegularFile, "big.bin")
                    {
                        DataStream = content,
                        Mode = (UnixFileMode)0x1A4,
                    },
                    ct
                );
                expected = Convert.ToHexStringLower(
                    await SHA256.HashDataAsync(new RepeatingStream(block, size), ct)
                );
            }
            layerHex = await TestImages.HashFileAsync(bigLayer, ct);
            string archive = Path.Combine(dir, "image.tar");
            configHex = await TestImages.WriteArchiveAsync(archive, [.. layers, bigLayer], env, ct);
            File.Delete(bigLayer);

            await using LinuxVm vm = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = ImageRef.FromArchive(archive),
                    Command = [],
                    Network = null,
                    MemoryMb = 512,
                },
                ct
            );
            ExecResult free = await vm.ExecAsync(["free", "-m"], ct);
            Log?.WriteLine(free.StdOut);
            ExecResult sum = await vm.ExecAsync(["sha256sum", "/big.bin"], ct);
            Assert.Equal(0, sum.ExitCode);
            Assert.Equal(expected, sum.StdOut[..64]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            TestImages.Forget([.. new[] { configHex, layerHex }.OfType<string>()]);
        }
    }

    /// <summary>M5 box 4, end to end: the second start of an image uses the converted image from the first.</summary>
    [Fact]
    public async Task ASecondStartReusesTheConvertedImage()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(10);
        (IReadOnlyList<string> layers, IReadOnlyList<string> env) = await TestImages.AlpineAsync(
            ct
        );
        string dir = Directory.CreateTempSubdirectory("microvm-cache-").FullName;
        string? configHex = null;
        string? layerHex = null;
        try
        {
            // A layer no other run has, so the first start must convert.
            string unique = Path.Combine(dir, "unique.tar");
            await using (FileStream f = File.Create(unique))
            await using (TarWriter tar = new(f, TarEntryFormat.Pax))
                await tar.WriteEntryAsync(
                    new PaxTarEntry(TarEntryType.RegularFile, "unique")
                    {
                        DataStream = new MemoryStream(
                            Encoding.UTF8.GetBytes(Guid.NewGuid().ToString())
                        ),
                    },
                    ct
                );
            layerHex = await TestImages.HashFileAsync(unique, ct);
            string archive = Path.Combine(dir, "image.tar");
            configHex = await TestImages.WriteArchiveAsync(archive, [.. layers, unique], env, ct);
            string converted = Path.Combine(
                BlobStore.DefaultRoot,
                "rootfs",
                $"{configHex}-erofs{ImagePipeline.ErofsFormatVersion}.img"
            );
            Assert.False(File.Exists(converted));

            LinuxVmOptions options = new()
            {
                Image = ImageRef.FromArchive(archive),
                Command = [],
                Network = null,
            };
            await using (LinuxVm first = await LinuxVm.StartAsync(options, ct))
                Assert.Equal(0, (await first.ExecAsync(["test", "-f", "/unique"], ct)).ExitCode);
            Assert.True(File.Exists(converted));
            DateTime written = File.GetLastWriteTimeUtc(converted);

            await using (LinuxVm second = await LinuxVm.StartAsync(options, ct))
                Assert.Equal(0, (await second.ExecAsync(["test", "-f", "/unique"], ct)).ExitCode);
            Assert.Equal(written, File.GetLastWriteTimeUtc(converted));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            TestImages.Forget([.. new[] { configHex, layerHex }.OfType<string>()]);
        }
    }

    /// <summary>A read-only stream of <paramref name="length"/> bytes: <paramref name="block"/> over and over.</summary>
    sealed class RepeatingStream(byte[] block, long length) : Stream
    {
        long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = (int)Math.Min(buffer.Length, length - _position);
            for (int done = 0; done < n; )
            {
                int at = (int)((_position + done) % block.Length);
                int chunk = Math.Min(n - done, block.Length - at);
                block.AsSpan(at, chunk).CopyTo(buffer[done..]);
                done += chunk;
            }
            _position += n;
            return n;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => length + offset,
            };

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
