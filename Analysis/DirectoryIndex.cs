using System.IO;

namespace RecoveryLab;

internal enum OriginKind { Unknown, Reconstructed, RecycleBin, Partial, RecycleUnknown, Journal }

internal readonly record struct FileOrigin(OriginKind Kind, string? Directory = null, DateTime? RecycledAtUtc = null)
{
    internal string Label => Kind switch
    {
        OriginKind.Reconstructed => "Reconstruído pela MFT",
        OriginKind.RecycleBin => "Identificado pelos metadados da Lixeira",
        OriginKind.Journal => "Nome no diário USN e pasta reconstruída pela MFT",
        OriginKind.Partial => "Caminho parcial",
        OriginKind.RecycleUnknown => "Lixeira · origem desconhecida",
        _ => "Origem desconhecida"
    };
}

internal readonly record struct DirectoryReference(ulong Number, ushort Sequence)
{
    internal bool MatchesSequence(ushort current, bool allowPrior) =>
        Sequence == current || (allowPrior && Sequence != 0 &&
            current == (Sequence == ushort.MaxValue ? 1 : Sequence + 1));
}

internal sealed class DirectoryIndex(char volumeLetter)
{
    private readonly record struct DirectoryEntry(string Name, DirectoryReference Parent, ushort Sequence, bool InUse);
    private readonly Dictionary<ulong, DirectoryEntry> _directories = [];
    private readonly Dictionary<ulong, RecycleMetadata> _recycledDirectories = [];
    private readonly Dictionary<DirectoryReference, FileOrigin> _origins = [];
    private readonly string _root = $@"{volumeLetter}:\";

    internal void Add(MftSlot slot, MftHeader header)
    {
        var reference = new DirectoryReference((ulong)slot.Number, header.Sequence);
        if (slot.Number == 5)
        {
            if (header.InUse)
                _directories[reference.Number] = new DirectoryEntry("", default, reference.Sequence, true);
            return;
        }

        try
        {
            var name = NtfsFileName.ChoosePrimary(MftRecordParser.ReadFileNames(slot.Record!));
            if (name is not null && IsDirectoryName(name.Name))
                _directories[reference.Number] = new DirectoryEntry(name.Name,
                    new(name.ParentRecord, name.ParentSequence), reference.Sequence, header.InUse);
        }
        catch (Exception ex) when (MftAnalysisService.IsStorageError(ex))
        {
            // Os caminhos abaixo deste diretório permanecem parciais.
        }
    }

    internal bool IsRecycleFolder(DirectoryReference reference) =>
        TryGetDirectory(reference, out var entry) &&
        entry.Name.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) &&
        TryGetDirectory(entry.Parent, out var parent) && IsRecycleRoot(parent);

    internal IEnumerable<(ulong Number, string Name, DirectoryReference Parent)> RecycleDirectories()
    {
        foreach (var (number, directory) in _directories)
        {
            if (directory.Name.StartsWith("$R", StringComparison.OrdinalIgnoreCase) && IsRecycleFolder(directory.Parent))
                yield return (number, directory.Name, directory.Parent);
        }
    }

    internal void SetRecycledDirectory(ulong number, RecycleMetadata metadata) =>
        _recycledDirectories[number] = metadata;

    internal FileOrigin Resolve(NtfsFileName? name, CancellationToken cancellationToken) =>
        name is null ? default : Resolve(new DirectoryReference(name.ParentRecord, name.ParentSequence), cancellationToken);

    internal FileOrigin Resolve(DirectoryReference reference, CancellationToken cancellationToken)
    {
        if (!_origins.TryGetValue(reference, out FileOrigin origin))
        {
            origin = ResolveChain(reference, cancellationToken);
            _origins.Add(reference, origin);
        }
        return origin;
    }

    private FileOrigin ResolveChain(DirectoryReference reference, CancellationToken cancellationToken)
    {
        var segments = new Stack<string>();
        var visited = new HashSet<ulong>();
        int characters = 0;
        while (TryGetDirectory(reference, out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference.Number == 5)
                return new(OriginKind.Reconstructed, _root + string.Join('\\', segments));
            if (_recycledDirectories.TryGetValue(reference.Number, out var recycled) &&
                recycled.Path.Length + characters < 32767)
            {
                string path = segments.Count == 0 ? recycled.Path : Path.Combine(recycled.Path, string.Join('\\', segments));
                return new(OriginKind.RecycleBin, path, recycled.RecycledAtUtc);
            }
            if (IsRecycleRoot(directory))
                return new(OriginKind.RecycleUnknown);
            if (!visited.Add(reference.Number))
                return default;

            characters += directory.Name.Length + 1;
            if (characters > 32767)
                break;

            segments.Push(directory.Name);
            reference = directory.Parent;
        }

        return segments.Count > 0 ? new(OriginKind.Partial, string.Join('\\', segments)) : default;
    }

    private bool TryGetDirectory(DirectoryReference reference, out DirectoryEntry directory) =>
        _directories.TryGetValue(reference.Number, out directory) &&
        reference.MatchesSequence(directory.Sequence, allowPrior: !directory.InUse);

    private bool IsRecycleRoot(DirectoryEntry entry) =>
        entry.Parent.Number == 5 && TryGetDirectory(entry.Parent, out _) &&
        entry.Name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase);

    private static readonly char[] InvalidNameCharacters = System.IO.Path.GetInvalidFileNameChars();

    private static bool IsDirectoryName(string value) => !string.IsNullOrWhiteSpace(value) &&
        value is not ("." or "..") && value.IndexOfAny(InvalidNameCharacters) == -1;
}
