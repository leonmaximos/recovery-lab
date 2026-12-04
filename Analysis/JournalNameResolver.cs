namespace RecoveryLab;

internal static class JournalNameResolver
{
    private sealed record Match(JournalEvent Original, bool Confirmed);

    internal static (int Names, int Dates) Apply(List<MftEntry> records, DirectoryIndex directories,
        Func<CancellationToken, IEnumerable<JournalEvent>> readEvents, CancellationToken cancellationToken)
    {
        var candidates = new Dictionary<ulong, int>();
        for (int i = 0; i < records.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = records[i];
            if (file.Header.Sequence != 0 && file.Names.Count > 0)
                candidates.Add((ulong)file.Number, i);
        }
        if (candidates.Count == 0)
            return (0, 0);

        var pending = new Dictionary<DirectoryReference, JournalEvent>();
        var matches = new Dictionary<DirectoryReference, Match>();
        var deletions = new Dictionary<int, JournalEvent>();
        foreach (var change in readEvents(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!candidates.TryGetValue(change.File.Number, out int index) || change.File.Sequence == 0)
                continue;
            var file = records[index];
            if (!change.File.MatchesSequence(file.Header.Sequence, allowPrior: true))
                continue;

            var primary = file.PrimaryName;
            bool findOriginalName = file.Origin.Kind == OriginKind.RecycleUnknown &&
                primary?.Name.StartsWith("$R", StringComparison.OrdinalIgnoreCase) == true;
            bool recycledName = findOriginalName && MatchesName(change, primary!);
            if ((change.Reason & NtfsJournal.Deleted) != 0)
            {
                if (recycledName && matches.TryGetValue(change.File, out Match? match))
                    matches[change.File] = match with { Confirmed = true };
                pending.Remove(change.File);

                // O fechamento pode repetir o motivo da exclusão. Use o primeiro evento da sequência.
                if (change.TimestampUtc.HasValue && file.Names.Any(name => MatchesName(change, name)) &&
                    (!deletions.TryGetValue(index, out var previous) ||
                        (previous.File.Sequence != file.Header.Sequence && change.File.Sequence == file.Header.Sequence)))
                    deletions[index] = change;
                continue;
            }

            if (!findOriginalName)
                continue;

            // O evento de fechamento pode repetir os motivos já processados.
            if ((change.Reason & NtfsJournal.Close) != 0)
                continue;

            if (recycledName && (change.Reason & NtfsJournal.NewName) != 0)
            {
                if (pending.Remove(change.File, out var original))
                    matches[change.File] = new Match(original, file.Header.Sequence == change.File.Sequence);
            }
            else if ((change.Reason & NtfsJournal.OldName) != 0 && change.Parent != ParentOf(primary!) &&
                     IsFileName(change.Name) && !directories.IsRecycleFolder(change.Parent))
            {
                pending[change.File] = change;
                matches.Remove(change.File);
            }
            else if ((change.Reason & NtfsJournal.NewName) != 0)
            {
                pending.Remove(change.File);
                matches.Remove(change.File);
            }
        }

        foreach (var (index, deletion) in deletions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            records[index] = records[index] with { DeletedAtUtc = deletion.TimestampUtc };
        }

        int restored = 0;
        foreach (var group in matches.Where(item => item.Value.Confirmed).GroupBy(item => item.Key.Number))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var originals = group.Select(item => (item.Value.Original.Name, item.Value.Original.Parent)).Distinct().ToArray();
            if (originals.Length != 1)
                continue;

            int index = candidates[group.Key];
            var original = originals[0];
            var file = records[index];
            var origin = directories.Resolve(original.Parent, cancellationToken);
            records[index] = file with
            {
                JournalName = original.Name,
                Origin = origin.Kind switch
                {
                    OriginKind.Reconstructed => new FileOrigin(OriginKind.Journal, origin.Directory),
                    OriginKind.Partial or OriginKind.RecycleBin => origin,
                    _ => file.Origin
                }
            };
            restored++;
        }
        return (restored, deletions.Count);
    }

    private static bool MatchesName(JournalEvent change, NtfsFileName name) =>
        change.Parent == ParentOf(name) && change.Name.Equals(name.Name, StringComparison.OrdinalIgnoreCase);

    private static DirectoryReference ParentOf(NtfsFileName name) => new(name.ParentRecord, name.ParentSequence);

    private static readonly char[] InvalidNameCharacters = System.IO.Path.GetInvalidFileNameChars();
    private static bool IsFileName(string name) => !string.IsNullOrWhiteSpace(name) &&
        name is not ("." or "..") && name.IndexOfAny(InvalidNameCharacters) == -1;
}
