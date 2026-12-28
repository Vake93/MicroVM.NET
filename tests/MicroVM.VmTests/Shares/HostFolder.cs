using System.Text;

namespace MicroVM.VmTests.Shares;

/// <summary>
/// A share's host folder as the guest sees it. On FAT and exFAT, macOS keeps extended attributes in AppleDouble files
/// ("._name") beside the files, which the guest doesn't see, and its exFAT driver lists names decomposed (NFD) but
/// finds them only in the composed form (NFC) they were created with. On other hosts and file systems this changes
/// nothing.
/// </summary>
internal static class HostFolder
{
    /// <summary>The names in a folder, in NFC, without AppleDouble files.</summary>
    public static List<string> Names(string folder, bool filesOnly = false) =>
        [
            .. (
                filesOnly
                    ? Directory.EnumerateFiles(folder)
                    : Directory.EnumerateFileSystemEntries(folder)
            )
                .Select(path => Path.GetFileName(path).Normalize(NormalizationForm.FormC))
                .Where(name => !IsAppleDouble(name)),
        ];

    /// <summary>Directory.Delete(folder, recursive: true), by NFC names.</summary>
    public static void Delete(string folder)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Directory.Delete(folder, recursive: true);
            return;
        }
        foreach (string entry in Directory.GetFileSystemEntries(folder))
        {
            string path = Path.Combine(
                folder,
                Path.GetFileName(entry).Normalize(NormalizationForm.FormC)
            );
            // A link is deleted, not followed. File.Delete ignores an AppleDouble file already gone with its file.
            if (Directory.Exists(path) && new FileInfo(path).LinkTarget is null)
                Delete(path);
            else
                File.Delete(path);
        }
        Directory.Delete(folder);
    }

    private static bool IsAppleDouble(string name) =>
        OperatingSystem.IsMacOS()
        && name.Length > 2
        && name.StartsWith("._", StringComparison.Ordinal);
}
