using System.IO;

namespace RecoveryLab;

internal sealed class FolderNode(string name, FolderNode? parent)
{
    private readonly Dictionary<string, FolderNode> _children = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<FolderNode>? _ordered;

    public string Name { get; } = name;
    public int Count { get; internal set; }
    public string CountText => RecordRow.FormatNumber(Count);
    public bool InitiallyExpanded => Parent is null || Parent.Parent is null;
    public IReadOnlyList<FolderNode> Children => _ordered ??= _children.Values
        .OrderBy(node => node.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    internal FolderNode? Parent { get; } = parent;
    public string Breadcrumb
    {
        get
        {
            var parts = new Stack<string>();
            for (FolderNode? node = this; node?.Parent is not null; node = node.Parent)
                parts.Push(node.Name);
            return parts.Count == 0 ? Name : string.Join('\\', parts);
        }
    }

    internal FolderNode Child(string name)
    {
        if (!_children.TryGetValue(name, out FolderNode? child))
        {
            child = new FolderNode(name, this);
            _children.Add(name, child);
        }
        return child;
    }

    internal bool IsWithin(FolderNode ancestor)
    {
        for (FolderNode? node = this; node is not null; node = node.Parent)
            if (node == ancestor)
                return true;

        return false;
    }
}

internal sealed class FolderTree(string title)
{
    private readonly Dictionary<long, FolderNode> _fileFolders = [];
    internal FolderNode Root { get; } = new(title, null);

    internal void Add(RecordRow row, string[] parts)
    {
        FolderNode node = Root;
        node.Count++;
        foreach (string part in parts)
        {
            node = node.Child(part);
            node.Count++;
        }
        _fileFolders.Add(row.Number, node);
    }

    internal bool Includes(RecordRow row, FolderNode? folder) =>
        _fileFolders.TryGetValue(row.Number, out var node) && (folder is null || node.IsWithin(folder));
}

internal sealed record FolderBrowser(RecordRow[] Rows, FolderTree All, FolderTree Personal)
{
    private static readonly char[] Separators = ['\\', '/'];

    internal static FolderBrowser Create(ScanResult result, CancellationToken cancellationToken)
    {
        var all = new FolderTree("Todo o volume");
        var personal = new FolderTree("Pastas pessoais");
        var rows = new RecordRow[result.Records.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = new RecordRow(result.Records[i]);
            rows[i] = row;
            string[] parts = GetParts(row.Entry.Origin);
            all.Add(row, parts);
            if (IsPersonal(row.Entry.Origin, parts))
                personal.Add(row, parts);
        }
        return new FolderBrowser(rows, all, personal);
    }

    private static string[] GetParts(FileOrigin origin)
    {
        if (origin.Kind == OriginKind.Partial && origin.Directory is string partial)
            return ["Caminhos parciais", .. partial.Split(Separators, StringSplitOptions.RemoveEmptyEntries)];

        if (origin.Directory is string directory && Path.GetPathRoot(directory) is { Length: > 0 } root)
            return [root.TrimEnd(Separators), .. directory[root.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries)];

        return [origin.Label];
    }

    private static bool IsPersonal(FileOrigin origin, string[] parts)
    {
        if (origin.Kind is not (OriginKind.Reconstructed or OriginKind.RecycleBin or OriginKind.Journal) || parts.Length < 3)
            return false;

        return (parts[1].Equals("Users", StringComparison.OrdinalIgnoreCase) ||
                parts[1].Equals("Usuários", StringComparison.OrdinalIgnoreCase)) &&
            !ExcludedProfiles.Contains(parts[2]) &&
            (parts.Length <= 3 || !parts[3].Equals("AppData", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly HashSet<string> ExcludedProfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Default", "Default User", "All Users"
    };
}
