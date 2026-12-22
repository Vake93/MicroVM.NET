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
        CancellationToken ct
    )
    {
        Flattener f = new(layerTars);
        for (int i = 0; i < layerTars.Count; i++)
        {
            FileStream file = File.OpenRead(layerTars[i]);
            await using ConfiguredAsyncDisposable fileScope = file.ConfigureAwait(false);
            await f.ApplyLayerAsync(i, file, ct).ConfigureAwait(false);
        }
        return f;
    }

    /// <summary>Build from in-memory layer streams. For tests.</summary>
    internal static async Task<Flattener> BuildAsync(
        IReadOnlyList<Stream> layers,
        CancellationToken ct
    )
    {
        Flattener f = new([]);
        for (int i = 0; i < layers.Count; i++)
        {
            layers[i].Position = 0;
            await f.ApplyLayerAsync(i, layers[i], ct).ConfigureAwait(false);
        }
        return f;
    }

    async Task ApplyLayerAsync(int layer, Stream tarStream, CancellationToken ct)
    {
        long start = tarStream.CanSeek ? tarStream.Position : -1;
        TarReader tar = new(tarStream, leaveOpen: true);
        int ordinal = -1;
        // Entries with extended attributes, and the inode each one set. Their raw values are read afterwards.
        Dictionary<int, Inode> withXattrs = [];
        Dictionary<Inode, int> lastSetBy = new(ReferenceEqualityComparer.Instance);
        try
        {
            TarEntry? e;
            while (
                (e = await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false))
                    is not null
            )
            {
                ordinal++;
                Inode? set = Apply(layer, ordinal, e);
                if (set is null)
                    continue;
                lastSetBy[set] = ordinal;
                if (
                    e is PaxTarEntry pax
                    && pax.ExtendedAttributes.Keys.Any(k =>
                        k.StartsWith(TarXattrs.PaxPrefix, StringComparison.Ordinal)
                    )
                )
                    withXattrs[ordinal] = set;
            }
        }
        catch (Exception ex)
            when (ex is InvalidDataException or FormatException or EndOfStreamException)
        {
            throw new ImagePipelineException(
                $"Layer {layer + 1} is not a valid tar archive: {ex.Message}",
                ex
            );
        }
        finally
        {
            await tar.DisposeAsync().ConfigureAwait(false);
        }
        if (withXattrs.Count > 0)
            await ReadXattrsAsync(layer, tarStream, start, withXattrs, lastSetBy, ct)
                .ConfigureAwait(false);
    }

    static async Task ReadXattrsAsync(
        int layer,
        Stream tarStream,
        long start,
        Dictionary<int, Inode> withXattrs,
        Dictionary<Inode, int> lastSetBy,
        CancellationToken ct
    )
    {
        if (start < 0)
            throw new ImagePipelineException(
                $"Layer {layer + 1} has extended attributes but can't be read twice."
            );
        tarStream.Position = start;
        Dictionary<int, List<Xattr>> raw;
        try
        {
            raw = await TarXattrs.ReadAsync(tarStream, ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new ImagePipelineException($"Layer {layer + 1} is truncated.", ex);
        }
        foreach ((int ordinal, Inode inode) in withXattrs)
        {
            if (!raw.TryGetValue(ordinal, out List<Xattr>? xattrs))
                throw new ImagePipelineException(
                    $"Layer {layer + 1}: could not read the extended attributes of entry {ordinal + 1}."
                );
            // A later entry for the same directory replaced this one's metadata.
            if (lastSetBy[inode] != ordinal)
                continue;
            Xattr[] kept = [.. xattrs.Where(x => TarXattrs.Keep(x.Name))];
            inode.Xattrs = kept.Length > 0 ? kept : null;
        }
    }

    /// <summary>Applies one entry. Returns the inode whose metadata it set, if any.</summary>
    Inode? Apply(int layer, int ordinal, TarEntry e)
    {
        List<string> parts = SplitPath(e.Name, layer);
        if (parts.Count == 0)
        {
            if (e.EntryType != TarEntryType.Directory)
                throw new ImagePipelineException(
                    $"Layer {layer + 1}: the root entry is not a directory."
                );
            SetMeta(Root.Inode, e);
            Root.Implicit = false;
            return Root.Inode;
        }

        string name = parts[^1];
        ReadOnlySpan<string> parentParts = CollectionsMarshal.AsSpan(parts)[..^1];

        if (name == OpaqueMarker)
        {
            FsNode dir = EnsureDirectory(parentParts, layer, e.ModificationTime);
            foreach (
                string lower in dir
                    .Entries.Where(c => c.Value.Layer < layer)
                    .Select(c => c.Key)
                    .ToArray()
            )
                dir.Entries.Remove(lower);
            return null;
        }
        if (name.StartsWith(WhiteoutPrefix, StringComparison.Ordinal))
        {
            string target = name[WhiteoutPrefix.Length..];
            if (target.Length == 0 || target is "." or "..")
                throw new ImagePipelineException(
                    $"Layer {layer + 1}: invalid whiteout '{e.Name}'."
                );
            FsNode? parent = Lookup(parentParts);
            if (
                parent?.Children is { } children
                && children.TryGetValue(target, out FsNode? victim)
                && victim.Layer < layer
            )
                children.Remove(target);
            return null;
        }

        FsNode parentNode = EnsureDirectory(parentParts, layer, e.ModificationTime);
        SortedDictionary<string, FsNode> siblings = parentNode.Entries;
        siblings.TryGetValue(name, out FsNode? existing);

        switch (e.EntryType)
        {
            case TarEntryType.Directory:
                if (existing is { Kind: NodeKind.Directory })
                {
                    SetMeta(existing.Inode, e);
                    existing.Layer = layer;
                    existing.Implicit = false;
                }
                else
                {
                    Inode dir = NewDir(0, 0, 0, default);
                    SetMeta(dir, e);
                    siblings[name] = new FsNode(name, parentNode, dir, layer)
                    {
                        Children = new(StringComparer.Ordinal),
                    };
                }
                break;

            case TarEntryType.RegularFile:
            case TarEntryType.V7RegularFile:
            case TarEntryType.ContiguousFile:
                siblings[name] = new FsNode(
                    name,
                    parentNode,
                    NewInode(NodeKind.File, e, size: e.Length, layer: layer, ordinal: ordinal),
                    layer
                );
                break;

            case TarEntryType.SymbolicLink:
                if (string.IsNullOrEmpty(e.LinkName) || e.LinkName.Contains('\0'))
                    throw new ImagePipelineException(
                        $"Layer {layer + 1}: symlink '{e.Name}' has an invalid target."
                    );
                siblings[name] = new FsNode(
                    name,
                    parentNode,
                    NewInode(NodeKind.Symlink, e, linkTarget: e.LinkName),
                    layer
                );
                break;

            case TarEntryType.HardLink:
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
                if (!ReferenceEquals(target, existing)) // a link to itself changes nothing
                    siblings[name] = new FsNode(name, parentNode, target.Inode, layer);
                return null; // the target's metadata stays as it is
            }

            case TarEntryType.CharacterDevice:
                siblings[name] = new FsNode(
                    name,
                    parentNode,
                    NewInode(
                        NodeKind.CharDevice,
                        e,
                        major: (e as PosixTarEntry)?.DeviceMajor ?? 0,
                        minor: (e as PosixTarEntry)?.DeviceMinor ?? 0
                    ),
                    layer
                );
                break;
            case TarEntryType.BlockDevice:
                siblings[name] = new FsNode(
                    name,
                    parentNode,
                    NewInode(
                        NodeKind.BlockDevice,
                        e,
                        major: (e as PosixTarEntry)?.DeviceMajor ?? 0,
                        minor: (e as PosixTarEntry)?.DeviceMinor ?? 0
                    ),
                    layer
                );
                break;
            case TarEntryType.Fifo:
                siblings[name] = new FsNode(name, parentNode, NewInode(NodeKind.Fifo, e), layer);
                break;

            default:
                throw new ImagePipelineException(
                    $"Layer {layer + 1}: entry '{e.Name}' has unsupported type {e.EntryType}."
                );
        }
        return siblings[name].Inode;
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

    /// <summary>Pass 2: write the tree. Content is read again from the layer tars given to <see cref="BuildAsync(IReadOnlyList{string}, CancellationToken)"/>.</summary>
    public Task WriteAsync(IRootfsWriter writer, CancellationToken ct) =>
        WriteAsync(writer, i => File.OpenRead(_layers[i]), ct);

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

        // Each file inode, keyed by where its content is, with all its names in tree order.
        Dictionary<(int Layer, int Ordinal), (Inode Inode, List<string> Names)> wanted = [];
        foreach (FsNode n in all.Where(n => n.Kind == NodeKind.File))
        {
            (int Layer, int Ordinal) key = (n.Inode.Layer, n.Inode.Ordinal);
            if (!wanted.TryGetValue(key, out (Inode Inode, List<string> Names) w))
                wanted[key] = w = (n.Inode, []);
            w.Names.Add(n.Path);
        }

        int layerCount = wanted.Count == 0 ? 0 : wanted.Keys.Max(k => k.Layer) + 1;
        for (int layer = 0; layer < layerCount; layer++)
        {
            if (!wanted.Keys.Any(k => k.Layer == layer))
                continue;
            Stream stream = openLayer(layer);
            await using ConfiguredAsyncDisposable streamScope = stream.ConfigureAwait(false);
            TarReader tar = new(stream, leaveOpen: true);
            await using ConfiguredAsyncDisposable tarScope = tar.ConfigureAwait(false);
            int ordinal = -1;
            TarEntry? e;
            while (
                (e = await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false))
                    is not null
            )
            {
                ordinal++;
                if (!wanted.Remove((layer, ordinal), out (Inode Inode, List<string> Names) w))
                    continue;
                if (e.Length != w.Inode.Size)
                    throw new ImagePipelineException(
                        $"Layer {layer + 1} changed between reads: '{w.Names[0]}' has a different size."
                    );
                await writer
                    .AddFileAsync(w.Names[0], w.Inode, e.DataStream ?? Stream.Null, ct)
                    .ConfigureAwait(false);
                foreach (string other in w.Names.Skip(1))
                    writer.AddHardLink(other, w.Names[0], w.Inode);
            }
        }
        if (wanted.Count > 0)
            throw new ImagePipelineException(
                $"Layer content changed between reads: {wanted.Count} file(s) not found in pass 2."
            );
    }
}
