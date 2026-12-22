namespace MicroVM.VmTests.Shares;

/// <summary>
/// The shared suite on a non-NTFS volume (M4: "a non-NTFS volume"). Set MICROVM_TEST_NONNTFS_DIR to an empty-able
/// folder on a FAT32 or exFAT volume: build/setup-test-volume.ps1 (Windows) or build/setup-test-volume.sh (Linux)
/// makes one. Without it these tests skip, and a skip is not a pass.
/// </summary>
public sealed class NonNtfsShareVmFixture : ShareVmFixture
{
    public const string Variable = "MICROVM_TEST_NONNTFS_DIR";

    public override bool KeepsLinuxMetadata => false;

    protected override string? CreateRoot()
    {
        string? dir = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrWhiteSpace(dir))
        {
            SkipReason = $"Set {Variable} to a folder on a FAT32 or exFAT volume to run these.";
            return null;
        }
        // FAT32 or exFAT: "FAT32"/"exFAT" on Windows, "vfat"/"msdos"/"exfat" on Linux.
        string fileSystem = HostDriver.Current.FileSystemOf(dir);
        if (!fileSystem.Contains("fat", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{Variable} ({dir}) is on a {fileSystem} volume; it must be FAT32 or exFAT."
            );
        return Directory
            .CreateDirectory(
                Path.Combine(dir, "microvm-shares-" + Guid.NewGuid().ToString("N")[..8])
            )
            .FullName;
    }
}

[Trait("Category", "Vm")]
public sealed class NonNtfsShareTests(NonNtfsShareVmFixture fx)
    : ShareSuite(fx),
        IClassFixture<NonNtfsShareVmFixture>;
