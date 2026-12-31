using System.Formats.Tar;
using MicroVM.Images;

namespace MicroVM.VmTests;

/// <summary>LinuxVmOptions.ImageCacheDirectory.</summary>
[Trait("Category", "Vm")]
public class ImageCacheTests
{
    /// <summary>
    /// Everything for the image is in the app's folder, and the app can delete that folder between VMs. Its path is one
    /// that is hard on openvmm: long, with spaces and other letters.
    /// </summary>
    [Fact]
    public async Task TheAppsFolderHoldsTheImageAndCanBeDeletedBetweenVms()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(5));
        using TestArchive image = await TestArchive.CreateAsync(
            (path, _) =>
                TestArchive.WriteLayerAsync(
                    path,
                    ct,
                    new PaxTarEntry(TarEntryType.RegularFile, "from-the-layer")
                    {
                        DataStream = new MemoryStream("yes"u8.ToArray()),
                    }
                ),
            ct
        );
        string parent = Directory.CreateTempSubdirectory("microvm-imagecache-").FullName;
        try
        {
            string cache = Path.Combine(parent, "my caché", new string('x', 200), "images");
            for (int run = 0; run < 2; run++)
            {
                await using (
                    LinuxVm vm = await LinuxVm.StartAsync(
                        new()
                        {
                            Image = ImageRef.FromArchive(image.FilePath),
                            ImageCacheDirectory = cache,
                            StartMainProcess = false,
                            Network = null,
                        },
                        ct
                    )
                )
                    Assert.Equal("yes"u8.ToArray(), await vm.ReadFileAsync("/from-the-layer", ct));

                Assert.Contains(FilesOf(image, cache), f =>
                    f.EndsWith(".img", StringComparison.Ordinal)
                );
                Assert.Empty(Directory.EnumerateFiles(Path.Combine(cache, "tmp")));
                Directory.Delete(cache, recursive: true); // no VM has a file in it open any more
            }
            Assert.Empty(FilesOf(image, BlobStore.DefaultRoot));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private static List<string> FilesOf(TestArchive image, string cache) =>
        [
            .. Directory.EnumerateFiles(
                cache,
                $"*{image.ConfigDigest}*",
                SearchOption.AllDirectories
            ),
        ];
}
