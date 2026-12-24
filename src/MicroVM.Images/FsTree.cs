namespace MicroVM.Images;

internal enum NodeKind
{
    Directory,
    File,
    Symlink,
    CharDevice,
    BlockDevice,
    Fifo,
}

/// <summary>
/// File data and metadata shared by all hard links to one file. For other kinds each node has its own inode.
/// </summary>
internal sealed class Inode
{
    public required NodeKind Kind { get; init; }

    /// <summary>Permission bits plus setuid, setgid and sticky (12 bits).</summary>
    public required int Mode { get; set; }
    public required int Uid { get; set; }
    public required int Gid { get; set; }
    public required DateTimeOffset MTime { get; set; }
    public string? LinkTarget { get; init; }
    public int DevMajor { get; init; }
    public int DevMinor { get; init; }

    /// <summary>File size and where pass 2 finds the content: the layer index and the entry's ordinal in that layer.</summary>
    public long Size { get; init; }
    public int Layer { get; init; } = -1;
    public int Ordinal { get; init; } = -1;

    /// <summary>Number of names in the final tree. Computed before writing.</summary>
    public int LinkCount { get; set; }

    /// <summary>Extended attributes from the layer (PAX <c>SCHILY.xattr.*</c>), such as file capabilities. null = none.</summary>
    public IReadOnlyList<Xattr>? Xattrs { get; set; }
}

/// <summary>One extended attribute: full name ("security.capability") and raw value.</summary>
internal sealed record Xattr(string Name, byte[] Value);

internal sealed class FsNode(string name, FsNode? parent, Inode inode, int layer)
{
    public string Name { get; } = name;
    public FsNode? Parent { get; } = parent;
    public Inode Inode { get; set; } = inode;

    /// <summary>The layer that last created or replaced this node. Whiteouts only remove nodes from lower layers.</summary>
    public int Layer { get; set; } = layer;
    public SortedDictionary<string, FsNode>? Children { get; private init; }

    /// <summary>An empty directory node. Names compare by ordinal, so the output is reproducible.</summary>
    public static FsNode Directory(string name, FsNode? parent, Inode inode, int layer) =>
        new(name, parent, inode, layer) { Children = new(StringComparer.Ordinal) };

    /// <summary>The children of a directory node; throws for any other kind.</summary>
    public SortedDictionary<string, FsNode> Entries =>
        Children
        ?? throw new InvalidOperationException(
            $"'{Path}' is not a directory in the flattened tree."
        );

    public NodeKind Kind => Inode.Kind;

    public string Path
    {
        get
        {
            List<string> parts = [];
            for (FsNode n = this; n.Parent is { } parent; n = parent)
                parts.Add(n.Name);
            parts.Reverse();
            return string.Join('/', parts);
        }
    }

    /// <summary>Every node below this one, parents first. Not recursive: an image chooses how deep the tree is.</summary>
    public IEnumerable<FsNode> Descendants()
    {
        Stack<FsNode> next = [];
        PushChildren(this);
        while (next.TryPop(out FsNode? node))
        {
            yield return node;
            PushChildren(node);
        }

        void PushChildren(FsNode node)
        {
            if (node.Children is { } children)
                foreach (FsNode child in children.Values.Reverse())
                    next.Push(child);
        }
    }
}
