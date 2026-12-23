using System.Formats.Tar;
using System.Runtime.InteropServices;

namespace MicroVM.Images;

/// <summary>
/// Merges image layers into one tree (pass 1, headers only), then streams the winning content of each file
/// into a rootfs writer (pass 2). See SPEC section 7, "Flattening rules".
/// </summary>
internal sealed class Flattener
{
    const string OpaqueMarker = ".wh..wh..opq";
    const string WhiteoutPrefix = ".wh.";
    const int ImplicitDirMode = 0x1ED; // 0755

    readonly IReadOnlyList<string> _layers;

    public FsNode Root { get; }

    Flattener(IReadOnlyList<string> layers)
    {
        _layers = layers;
        Root = new FsNode("", null, NewDir(ImplicitDirMode, 0, 0, DateTimeOffset.UnixEpoch), 0)
        {
            Children = new(StringComparer.Ordinal),
            Implicit = true,
        };
    }

    /// <summary>Pass 1: read the headers of each uncompressed layer tar, in order, and build the final tree.</summary>
    public static async Task<Flattener> BuildAsync(
        IReadOnlyList<string> layerTars,
        ImageLimits limits,
        CancellationToken ct
    )
    {
        Flattener f = new(layerTars);
        HeaderBudget budget = new(limits);
        for (int i = 0; i < layerTars.Count; i++)
        {
            FileStream file = OpenTar(layerTars[i], 1 << 16);
            await using ConfiguredAsyncDisposable fileScope = file.ConfigureAwait(false);
            await f.ApplyLayerAsync(i, file, budget, ct).ConfigureAwait(false);
        }
        return f;
    }

    /// <summary>Build from in-memory layer streams. For tests.</summary>
    internal static async Task<Flattener> BuildAsync(
        IReadOnlyList<Stream> layers,
        ImageLimits limits,
        CancellationToken ct
    )
    {
        Flattener f = new([]);
        HeaderBudget budget = new(limits);
        for (int i = 0; i < layers.Count; i++)
        {
            layers[i].Position = 0;
            await f.ApplyLayerAsync(i, layers[i], budget, ct).ConfigureAwait(false);
        }
        return f;
    }

    static FileStream OpenTar(string path, int bufferSize) =>
        new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize,
            FileOptions.SequentialScan
        );

    async Task ApplyLayerAsync(
        int layer,
        Stream tarStream,
        HeaderBudget budget,
        CancellationToken ct
    )
    {
        try
        {
            // First our own walk, which checks sizes before TarReader reads the headers into memory.
            Dictionary<int, List<Xattr>> xattrs = await TarXattrs
                .ReadAsync(tarStream, budget, ct)
                .ConfigureAwait(false);
            tarStream.Position = 0;
            TarReader tar = new(tarStream, leaveOpen: true);
            await using ConfiguredAsyncDisposable tarScope = tar.ConfigureAwait(false);
            int ordinal = -1;
            TarEntry? e;
            while (
                (e = await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false))
                    is not null
            )
            {
                ordinal++;
                Inode? set = Apply(layer, ordinal, e);
                if (set is not null && xattrs.TryGetValue(ordinal, out List<Xattr>? own))
                    set.Xattrs = own;
            }
        }
        catch (Exception ex)
            when (ex
                    is InvalidDataException
                        or FormatException
                        or EndOfStreamException
                        or OverflowException
                        or NotSupportedException // entry types TarReader can't read, such as GNU sparse files
            )
        {
            throw new ImagePipelineException(
                $"Layer {layer + 1} is not a valid tar archive: {ex.Message}",
                ex
            );
        }
    }

    /// <summary>Applies one entry. Returns the inode whose metadata it set, if any.</summary>
    Inode? Apply(int layer, int ordinal, TarEntry e)
    {
        if (e.EntryType == TarEntryType.GlobalExtendedAttributes)
            return null; // defaults for the whole tar, such as git archive's commit id
        List<string> parts = SplitPath(e.Name, layer);
        if (parts.Count == 0)
            return SetRoot(layer, e);

        string name = parts[^1];
        ReadOnlySpan<string> parentParts = CollectionsMarshal.AsSpan(parts)[..^1];

        if (name == OpaqueMarker)
        {
            RemoveLower(EnsureDirectory(parentParts, layer, e.ModificationTime), layer);
            return null;
        }
        if (name.StartsWith(WhiteoutPrefix, StringComparison.Ordinal))
        {
            ApplyWhiteout(layer, parentParts, name[WhiteoutPrefix.Length..], e);
            return null;
        }

        FsNode parent = EnsureDirectory(parentParts, layer, e.ModificationTime);
        if (e.EntryType == TarEntryType.Directory)
            return SetDirectory(layer, parent, name, e);
        if (e.EntryType == TarEntryType.HardLink)
        {
            AddHardLink(layer, parent, name, e);
            return null; // the target's metadata stays as it is
        }

        Inode inode = NewNonDirectory(layer, ordinal, e);
        parent.Entries[name] = new FsNode(name, parent, inode, layer);
        return inode;
    }

    Inode SetRoot(int layer, TarEntry e)
    {
        if (e.EntryType != TarEntryType.Directory)
            throw new ImagePipelineException(
                $"Layer {layer + 1}: the root entry is not a directory."
            );
        SetMeta(Root.Inode, e);
        Root.Implicit = false;
        return Root.Inode;
    }

    void ApplyWhiteout(int layer, ReadOnlySpan<string> parentParts, string target, TarEntry e)
    {
        if (target.Length == 0 || target is "." or "..")
            throw new ImagePipelineException($"Layer {layer + 1}: invalid whiteout '{e.Name}'.");
        FsNode? parent = Lookup(parentParts);
        if (
            parent?.Children is { } children
            && children.TryGetValue(target, out FsNode? victim)
            && victim.Layer < layer
        )
            children.Remove(target);
    }

    /// <summary>A directory over a directory keeps what is in it; over anything else it starts empty.</summary>
    static Inode SetDirectory(int layer, FsNode parent, string name, TarEntry e)
    {
        if (
            parent.Entries.TryGetValue(name, out FsNode? existing)
            && existing.Kind == NodeKind.Directory
        )
        {
            SetMeta(existing.Inode, e);
            existing.Layer = layer;
            existing.Implicit = false;
            return existing.Inode;
        }
        Inode dir = NewDir(0, 0, 0, default);
        SetMeta(dir, e);
        parent.Entries[name] = new FsNode(name, parent, dir, layer)
        {
            Children = new(StringComparer.Ordinal),
        };
        return dir;
    }

    void AddHardLink(int layer, FsNode parent, string name, TarEntry e)
    {
        List<string> targetParts = SplitPath(e.LinkName, layer);
        FsNode target = Lookup(CollectionsMarshal.AsSpan(targetParts))
            ?? throw new ImagePipelineException(
                $"Layer {layer + 1}: hard link '{e.Name}' points to '{e.LinkName}', which does not exist."
            );
        if (target.Kind == NodeKind.Directory)
            throw new ImagePipelineException(
                $"Layer {layer + 1}: hard link '{e.Name}' points to a directory."
            );
        parent.Entries.TryGetValue(name, out FsNode? existing);
        if (!ReferenceEquals(target, existing)) // a link to itself changes nothing
            parent.Entries[name] = new FsNode(name, parent, target.Inode, layer);
    }

    /// <summary>The inode for an entry that is neither a directory nor a hard link.</summary>
    static Inode NewNonDirectory(int layer, int ordinal, TarEntry e) =>
        e.EntryType switch
        {
            TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile =>
                NewInode(NodeKind.File, e, size: e.Length, layer: layer, ordinal: ordinal),
            TarEntryType.SymbolicLink => NewSymlink(layer, e),
            TarEntryType.CharacterDevice => NewDevice(NodeKind.CharDevice, e),
            TarEntryType.BlockDevice => NewDevice(NodeKind.BlockDevice, e),
            TarEntryType.Fifo => NewInode(NodeKind.Fifo, e),
            _ => throw new ImagePipelineException(
                $"Layer {layer + 1}: entry '{e.Name}' has unsupported type {e.EntryType}."
            ),
        };

    static Inode NewSymlink(int layer, TarEntry e)
    {
        if (e.LinkName is not { Length: > 0 and < 4096 } || e.LinkName.Contains('\0'))
            throw new ImagePipelineException(
                $"Layer {layer + 1}: symlink '{e.Name}' has an invalid target."
            );
        return NewInode(NodeKind.Symlink, e, linkTarget: e.LinkName);
    }

    static Inode NewDevice(NodeKind kind, TarEntry e) =>
        NewInode(
            kind,
            e,
            major: (e as PosixTarEntry)?.DeviceMajor ?? 0,
            minor: (e as PosixTarEntry)?.DeviceMinor ?? 0
        );

    /// <summary>
    /// Removes everything lower layers put under a directory, however deep, so the result is the same wherever in its
    /// layer the opaque marker stands. SplitPath limits the depth.
    /// </summary>
    static void RemoveLower(FsNode dir, int layer)
    {
        foreach (FsNode child in dir.Entries.Values.ToArray())
        {
            if (child.Kind == NodeKind.Directory)
                RemoveLower(child, layer);
            if (child.Layer >= layer)
                continue;
            if (child.Kind == NodeKind.Directory && child.Entries.Count > 0)
            {
                // This layer has files in it, but no entry for the directory itself.
                child.Inode = NewDir(
                    ImplicitDirMode,
                    0,
                    0,
                    child.Entries.Values.First().Inode.MTime
                );
                child.Layer = layer;
                child.Implicit = true;
            }
            else
                dir.Entries.Remove(child.Name);
        }
    }

    /// <summary>Walk to a directory, creating missing parents and replacing non-directories. Never follows symlinks.</summary>
    FsNode EnsureDirectory(ReadOnlySpan<string> parts, int layer, DateTimeOffset mtime)
    {
        FsNode node = Root;
        foreach (string p in parts)
        {
            if (!node.Entries.TryGetValue(p, out FsNode? child) || child.Kind != NodeKind.Directory)
            {
                child = new FsNode(p, node, NewDir(ImplicitDirMode, 0, 0, mtime), layer)
                {
                    Children = new(StringComparer.Ordinal),
                    Implicit = true,
                };
                node.Entries[p] = child;
            }
            node = child;
        }
        return node;
    }

    /// <summary>Find a node without creating anything or following symlinks.</summary>
    FsNode? Lookup(ReadOnlySpan<string> parts)
    {
        FsNode node = Root;
        foreach (string p in parts)
        {
            if (node.Children is null || !node.Children.TryGetValue(p, out FsNode? child))
                return null;
            node = child;
        }
        return node;
    }

    /// <summary>Normalise a tar path into components. Rejects paths that resolve above the root.</summary>
    internal static List<string> SplitPath(string path, int layer)
    {
        if (path.Contains('\0'))
            throw new ImagePipelineException($"Layer {layer + 1}: a path contains a NUL byte.");
        // Linux's PATH_MAX, which also limits how deep the tree gets.
        if (path.Length > 4096)
            throw new ImagePipelineException(
                $"Layer {layer + 1}: a path of {path.Length} characters is longer than Linux allows: '{path[..80]}...'."
            );
        List<string> parts = [];
        foreach (string p in path.Split('/'))
        {
            if (p.Length == 0 || p == ".")
                continue;
            if (p == "..")
            {
                if (parts.Count == 0)
                    throw new ImagePipelineException(
                        $"Layer {layer + 1}: entry '{path}' points outside the image root."
                    );
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(p);
        }
        return parts;
    }

    static Inode NewDir(int mode, int uid, int gid, DateTimeOffset mtime) =>
        new()
        {
            Kind = NodeKind.Directory,
            Mode = mode,
            Uid = uid,
            Gid = gid,
            MTime = mtime,
        };

    static Inode NewInode(
        NodeKind kind,
        TarEntry e,
        long size = 0,
        int layer = -1,
        int ordinal = -1,
        string? linkTarget = null,
        int major = 0,
        int minor = 0
    ) =>
        new()
        {
            Kind = kind,
            Mode = (int)e.Mode & 0xFFF,
            Uid = e.Uid,
            Gid = e.Gid,
            MTime = e.ModificationTime,
            Size = size,
            Layer = layer,
            Ordinal = ordinal,
            LinkTarget = linkTarget,
            DevMajor = major,
            DevMinor = minor,
        };

    static void SetMeta(Inode inode, TarEntry e)
    {
        inode.Mode = (int)e.Mode & 0xFFF;
        inode.Uid = e.Uid;
        inode.Gid = e.Gid;
        inode.MTime = e.ModificationTime;
        inode.Xattrs = null; // the entry's own, if any, are read after the layer
    }

    /// <summary>Pass 2: write the tree, reading content again from the layer tars.</summary>
    public Task WriteAsync(IRootfsWriter writer, CancellationToken ct) =>
        WriteAsync(writer, i => OpenTar(_layers[i], 1 << 20), ct);

    internal async Task WriteAsync(
        IRootfsWriter writer,
        Func<int, Stream> openLayer,
        CancellationToken ct
    )
    {
        FsNode[] all = [.. Root.Descendants()];
        foreach (FsNode n in all)
            n.Inode.LinkCount = 0;
        foreach (FsNode n in all)
            n.Inode.LinkCount++;

        WriteNamesWithoutContent(writer, all);

        Dictionary<(int Layer, int Ordinal), FileContent> wanted = CollectFiles(all);
        int layerCount = wanted.Count == 0 ? 0 : wanted.Keys.Max(k => k.Layer) + 1;
        for (int layer = 0; layer < layerCount; layer++)
        {
            if (!wanted.Keys.Any(k => k.Layer == layer))
                continue;
            Stream stream = openLayer(layer);
            await using ConfiguredAsyncDisposable streamScope = stream.ConfigureAwait(false);
            await WriteLayerFilesAsync(writer, layer, stream, wanted, ct).ConfigureAwait(false);
        }
        if (wanted.Count > 0)
            throw new ImagePipelineException(
                $"Layer content changed between reads: {wanted.Count} file(s) not found in pass 2."
            );
    }

    /// <summary>The root, every directory, then symlinks and special files.</summary>
    void WriteNamesWithoutContent(IRootfsWriter writer, FsNode[] all)
    {
        writer.AddRoot(Root.Inode);
        foreach (FsNode n in all.Where(n => n.Kind == NodeKind.Directory))
            writer.AddDirectory(n.Path, n.Inode);
        foreach (FsNode n in all)
        {
            if (n.Kind == NodeKind.Symlink)
                writer.AddSymlink(n.Path, n.Inode);
            else if (n.Kind is NodeKind.CharDevice or NodeKind.BlockDevice or NodeKind.Fifo)
                writer.AddSpecial(n.Path, n.Inode);
        }
    }

    /// <summary>Each file inode, keyed by where its content is, with all its names in tree order.</summary>
    static Dictionary<(int Layer, int Ordinal), FileContent> CollectFiles(FsNode[] all)
    {
        Dictionary<(int Layer, int Ordinal), FileContent> files = [];
        foreach (FsNode n in all.Where(n => n.Kind == NodeKind.File))
        {
            (int Layer, int Ordinal) key = (n.Inode.Layer, n.Inode.Ordinal);
            if (!files.TryGetValue(key, out FileContent file))
                files[key] = file = new(n.Inode, []);
            file.Names.Add(n.Path);
        }
        return files;
    }

    /// <summary>Writes the files whose content is in this layer, removing each from <paramref name="wanted"/>.</summary>
    static async Task WriteLayerFilesAsync(
        IRootfsWriter writer,
        int layer,
        Stream stream,
        Dictionary<(int Layer, int Ordinal), FileContent> wanted,
        CancellationToken ct
    )
    {
        TarReader tar = new(stream, leaveOpen: true);
        await using ConfiguredAsyncDisposable tarScope = tar.ConfigureAwait(false);
        int ordinal = -1;
        TarEntry? e;
        while (
            (e = await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false)) is not null
        )
        {
            ordinal++;
            if (!wanted.Remove((layer, ordinal), out FileContent file))
                continue;
            if (e.Length != file.Inode.Size)
                throw new ImagePipelineException(
                    $"Layer {layer + 1} changed between reads: '{file.Names[0]}' has a different size."
                );
            await writer
                .AddFileAsync(file.Names[0], file.Inode, e.DataStream ?? Stream.Null, ct)
                .ConfigureAwait(false);
            foreach (string other in file.Names.Skip(1))
                writer.AddHardLink(other, file.Names[0], file.Inode);
        }
    }

    readonly record struct FileContent(Inode Inode, List<string> Names);
}
