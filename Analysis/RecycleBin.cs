using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace RecoveryLab;

internal readonly record struct RecycleMetadata(string Path, ulong Size, DateTime? RecycledAtUtc);

internal static class RecycleBin
{
    private readonly record struct RecycleKey(DirectoryReference Parent, string Suffix);

    internal static void ApplyOriginalMetadata(MftScan scan, List<MftEntry> records, DirectoryIndex directories,
        NtfsClusterBitmap? bitmap, CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<RecycleKey, RecycleMetadata>();
        var ambiguous = new HashSet<RecycleKey>();
        foreach (var entry in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.Recovery.IsEligible || Key(entry.PrimaryName, "$I") is not RecycleKey key)
                continue;

            try
            {
                if (ambiguous.Contains(key) || !directories.IsRecycleFolder(key.Parent))
                    continue;
                var slot = scan.ReadRecord(entry.Number);
                if (slot.Record is not byte[] record ||
                    !System.Security.Cryptography.SHA256.HashData(record).AsSpan().SequenceEqual(entry.Fingerprint))
                    continue;
                var content = scan.OpenContent(slot);
                if (content.Size is < 28 or > 131100 || !MftAnalysisService.Assess(content, scan.Volume, bitmap, cancellationToken).IsEligible)
                    continue;
                if (ReadOriginalMetadata(content.Read(0, (int)content.Size)) is not { } item)
                    continue;
                if (metadata.TryGetValue(key, out var existing) && existing != item)
                {
                    metadata.Remove(key);
                    ambiguous.Add(key);
                }
                else
                {
                    metadata.TryAdd(key, item);
                }
            }
            catch (Exception ex) when (MftAnalysisService.IsStorageError(ex))
            {
                // A recuperação do $R ainda pode usar o nome registrado na MFT.
            }
        }

        if (metadata.Count == 0)
            return;

        foreach (var (number, name, parent) in directories.RecycleDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // O tamanho do item no $I não serve para validar o par de uma pasta.
            if (name.Length > 2 && metadata.TryGetValue(new(parent, name[2..].ToUpperInvariant()), out var item))
                directories.SetRecycledDirectory(number, item);
        }

        for (int i = 0; i < records.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = records[i];
            ulong? size = entry.Recovery.Size is long measured ? (ulong)measured : entry.MainStream?.DataSize;
            if (Key(entry.PrimaryName, "$R") is RecycleKey key && metadata.TryGetValue(key, out var item) &&
                (size is null || size == item.Size))
            {
                records[i] = entry with
                {
                    OriginalPath = item.Path,
                    Origin = new FileOrigin(OriginKind.RecycleBin, Path.GetDirectoryName(item.Path), item.RecycledAtUtc)
                };
            }
        }
    }

    private static RecycleKey? Key(NtfsFileName? name, string prefix)
    {
        if (name is null || name.Name.Length <= 2 || !name.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        return new RecycleKey(new(name.ParentRecord, name.ParentSequence), name.Name[2..].ToUpperInvariant());
    }

    internal static RecycleMetadata? ReadOriginalMetadata(ReadOnlySpan<byte> data)
    {
        if (data.Length < 28)
            return null;

        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(data[8..]);
        string path;
        switch (BinaryPrimitives.ReadUInt64LittleEndian(data))
        {
            case 1 when data.Length == 544:
                path = Encoding.Unicode.GetString(data[24..]);
                int terminator = path.IndexOf('\0');
                if (terminator < 0)
                    return null;
                path = path[..terminator];
                break;

            case 2:
                uint chars = BinaryPrimitives.ReadUInt32LittleEndian(data[24..]);
                if (chars == 0 || chars > (uint)((data.Length - 28) / 2))
                    return null;
                path = Encoding.Unicode.GetString(data.Slice(28, (int)chars * 2)).TrimEnd('\0');
                break;

            default:
                return null;
        }

        if (!Path.IsPathFullyQualified(path) || path.IndexOf('\0') >= 0 ||
            string.IsNullOrWhiteSpace(Path.GetFileName(path)))
            return null;

        ulong fileTime = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        return new(path, size, fileTime == 0 ? null : MftRecordParser.ReadNtfsTime(fileTime));
    }
}
