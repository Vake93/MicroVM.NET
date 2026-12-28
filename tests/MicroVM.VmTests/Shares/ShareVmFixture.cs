namespace MicroVM.VmTests.Shares;

/// <summary>
/// One VM shared by a test class, with shares <c>rw</c> (/mnt/rw), <c>ro</c> (/mnt/ro, holds readme.txt), <c>nested</c>
/// (a mount point the agent must create) and <c>linked</c> (/var/run/share-test, which must land in /run because
/// Alpine's /var/run links there). Host folders live under <see cref="CreateRoot"/>, which a subclass can move.
/// </summary>
public class ShareVmFixture : IAsyncLifetime
{
    public const string ReadmeText = "read only\n";
    private LinuxVm? _vm;

    public string Root { get; private set; } = "";
    public string Rw => Path.Combine(Root, "rw");
    public string Ro => Path.Combine(Root, "ro");
    public string Nested => Path.Combine(Root, "nested");
    public string Linked => Path.Combine(Root, "linked");

    /// <summary>A new, empty folder for the share roots, or null with <see cref="SkipReason"/> set.</summary>
    protected virtual string? CreateRoot() =>
        Directory.CreateTempSubdirectory("microvm-shares-").FullName;

    /// <summary>Why there is no VM, for the tests to skip with.</summary>
    protected string? SkipReason { get; set; }

    /// <summary>
    /// Whether the host file system can keep Linux metadata (modes, owners, symlinks). NTFS can; FAT32 and exFAT
    /// can't, and the suite then checks the documented fallback instead.
    /// </summary>
    public virtual bool KeepsLinuxMetadata => true;

    public async ValueTask InitializeAsync()
    {
        HostCapabilities caps = LinuxVm.GetCapabilities();
        if (!caps.CanRun)
        {
            SkipReason = caps.Reason ?? "This host can't run VMs.";
            return;
        }
        string? root = CreateRoot();
        if (root is null)
        {
            SkipReason ??= "No folder for the shares.";
            return;
        }
        Root = root;
        foreach (string d in new[] { Rw, Ro, Nested, Linked })
            Directory.CreateDirectory(d);
        await File.WriteAllTextAsync(Path.Combine(Ro, "readme.txt"), ReadmeText);

        using CancellationTokenSource cts = new(TimeSpan.FromMinutes(5));
        _vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                StartMainProcess = false,
                MemoryMb = 1024,
                Shares =
                {
                    new(Rw, "/mnt/rw"),
                    new(Ro, "/mnt/ro") { ReadOnly = true },
                    new(Nested, "/srv/deep/nested/share"),
                    new(Linked, "/var/run/share-test"),
                },
            },
            cts.Token
        );
    }

    /// <summary>The VM, or a skip (a failure where a hypervisor is required) when there is none.</summary>
    public LinuxVm Vm
    {
        get
        {
            if (_vm is not null)
                return _vm;
            VmTest.RequireHypervisor();
            Assert.Skip(SkipReason ?? "The share VM did not start.");
            throw new InvalidOperationException("not reached");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_vm is not null)
            await _vm.DisposeAsync();
        if (Root.Length > 0 && Directory.Exists(Root))
            HostFolder.Delete(Root);
        GC.SuppressFinalize(this);
    }
}
