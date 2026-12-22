namespace MicroVM.VmTests.Shares;

/// <summary>
/// One VM shared by a test class, with these shares (SPEC section 10):
/// <list type="bullet">
/// <item><c>rw</c> at <c>/mnt/rw</c>, read-write;</item>
/// <item><c>ro</c> at <c>/mnt/ro</c>, read-only, holding <c>readme.txt</c>;</item>
/// <item><c>nested</c> at <c>/srv/deep/nested/share</c>, a mount point the agent must create;</item>
/// <item><c>linked</c> at <c>/var/run/share-test</c>: in Alpine /var/run links to /run, so it appears at
/// <c>/run/share-test</c> if the agent resolves symlinks inside the image.</item>
/// </list>
/// The host folders live under <see cref="CreateRoot"/>, which a subclass can move to another volume.
/// </summary>
public class ShareVmFixture : IAsyncLifetime
{
    public const string ReadmeText = "read only\n";
    LinuxVm? _vm;
    string? _skip;

    public string Root { get; private set; } = "";
    public string Rw => Path.Combine(Root, "rw");
    public string Ro => Path.Combine(Root, "ro");
    public string Nested => Path.Combine(Root, "nested");
    public string Linked => Path.Combine(Root, "linked");

    /// <summary>A new, empty folder for the share roots, or null with <see cref="SkipReason"/> set.</summary>
    protected virtual string? CreateRoot() =>
        Directory.CreateTempSubdirectory("microvm-shares-").FullName;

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
            _skip = caps.Reason ?? "This host can't run VMs.";
            return;
        }
        string? root = CreateRoot();
        if (root is null)
        {
            _skip = SkipReason ?? "No folder for the shares.";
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
                Command = [],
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
            Assert.Skip(_skip ?? "The share VM did not start.");
            throw new InvalidOperationException("not reached");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_vm is not null)
            await _vm.DisposeAsync();
        if (Root.Length > 0 && Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
