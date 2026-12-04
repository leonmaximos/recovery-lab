using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;

namespace RecoveryLab;

internal enum RecoveryState { Resident, FreeClusters, Reallocated, Unavailable }

internal sealed record RecoveryAssessment(RecoveryState State, string Detail, long? Size = null)
{
    internal bool IsEligible => State is RecoveryState.Resident or RecoveryState.FreeClusters;
}

internal sealed record MftEntry(long Number, MftHeader Header, IReadOnlyList<NtfsFileName> Names,
    NtfsStandardInformation? StandardInformation, IReadOnlyList<NtfsAttribute> Attributes,
    IReadOnlyList<NtfsDataStream> Streams, IReadOnlyList<string> Warnings, RecoveryAssessment Recovery,
    byte[]? Fingerprint, string? OriginalPath = null, FileOrigin Origin = default, string? JournalName = null,
    DateTime? DeletedAtUtc = null)
{
    public NtfsFileName? PrimaryName => NtfsFileName.ChoosePrimary(Names);

    internal bool IsRecycleMetadata => Origin.Kind == OriginKind.RecycleUnknown &&
        PrimaryName?.Name.StartsWith("$I", StringComparison.OrdinalIgnoreCase) == true;

    public NtfsDataStream? MainStream => Streams.FirstOrDefault(stream => stream.Name is null
        && (stream.IsResident || stream.StartVcn == 0));

    internal string DisplayName => OriginalPath is not null ? Path.GetFileName(OriginalPath)
        : JournalName ?? PrimaryName?.Name ?? $"Registro {Number}";
}

internal sealed record ScanProgress(long Examined, long Total, string? Detail = null);

internal sealed record ScanResult(NtfsVolume Volume, string VolumeId, long Examined, long MftSize,
    long ValidRecords, IReadOnlyList<MftEntry> Records, long InvalidSignatures, long FixupFailures,
    long AttributeFailures, IReadOnlyList<string> FixupExamples, string? BitmapWarning, string? JournalInfo = null)
{
    public long Errors => FixupFailures + AttributeFailures + (BitmapWarning is null ? 0 : 1);
}

internal static class MftAnalysisService
{
    internal static ScanResult Analyze(Func<long, int, byte[]> readBytes, string volumeId, char volumeLetter,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default,
        Func<CancellationToken, IEnumerable<JournalEvent>>? readJournal = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scan = MftScan.Open(readBytes);
        NtfsClusterBitmap? bitmap = null;
        string? bitmapWarning = null;
        try { bitmap = new NtfsClusterBitmap(scan); }
        catch (Exception ex) when (IsStorageError(ex)) { bitmapWarning = ex.Message; }

        List<MftEntry> records = [];
        var directories = new DirectoryIndex(volumeLetter);
        List<string> fixupExamples = [];
        long invalidSignatures = 0;
        long fixupFailures = 0;
        long attributeFailures = 0;
        long valid = 0;
        var progressTimer = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report(new ScanProgress(0, scan.RecordCount));

        foreach (var slot in scan.Inspect(cancellationToken))
        {
            if (slot.FixupError is string fixupError)
            {
                fixupFailures++;
                if (fixupExamples.Count < 3)
                    fixupExamples.Add($"Registro {slot.Number} · {fixupError}");
            }
            else if (slot.Header is not MftHeader header)
            {
                invalidSignatures++;
            }
            else
            {
                valid++;
                if (header is { IsDirectory: true, BaseReference: 0 })
                    directories.Add(slot, header);
                else if (slot.Number >= 16 && header is { InUse: false, IsDirectory: false, BaseReference: 0 })
                {
                    var entry = ReadEntry(scan, slot, header, bitmap, cancellationToken);
                    records.Add(entry);
                    if (entry.Warnings.Count > 0)
                        attributeFailures++;
                }
            }

            long examined = slot.Number + 1;
            if (progress is not null && (progressTimer.ElapsedMilliseconds >= 100 || examined == scan.RecordCount))
            {
                progress.Report(new ScanProgress(examined, scan.RecordCount));
                progressTimer.Restart();
            }
        }

        progress?.Report(new ScanProgress(0, 0, "Reconstruindo as pastas de origem…"));
        RecycleBin.ApplyOriginalMetadata(scan, records, directories, bitmap, cancellationToken);
        for (int i = 0; i < records.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = records[i];
            if (entry.OriginalPath is null)
                records[i] = entry with { Origin = directories.Resolve(entry.PrimaryName, cancellationToken) };
        }
        string? journalInfo = null;
        if (readJournal is not null && records.Count > 0)
        {
            progress?.Report(new ScanProgress(0, 0, "Procurando nomes e datas de exclusão no diário USN…"));
            try
            {
                var (names, dates) = JournalNameResolver.Apply(records, directories, readJournal, cancellationToken);
                journalInfo = $"Nomes confirmados: {names}. Datas de exclusão confirmadas: {dates}.";
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                journalInfo = $"O diário USN não pôde ser consultado. {ex.Message}";
            }
        }

        return new ScanResult(scan.Volume, volumeId, scan.RecordCount, scan.MftSize, valid, records,
            invalidSignatures, fixupFailures, attributeFailures, fixupExamples, bitmapWarning, journalInfo);
    }

    internal static RecoveryAssessment Assess(NtfsContent content, NtfsVolume volume, NtfsClusterBitmap? bitmap,
        CancellationToken cancellationToken)
    {
        if (content.Resident is not null)
            return new(RecoveryState.Resident, "Os bytes do arquivo estão no registro da MFT.", content.Size);

        ulong initializedClusters = (ulong)(content.Initialized / volume.ClusterSize) +
            (content.Initialized % volume.ClusterSize == 0 ? 0u : 1u);
        foreach (var run in content.Map!.Runs)
        {
            if (run.StartVcn >= initializedClusters)
                break;
            if (run.StartLcn is not long lcn)
                continue;

            ulong count = Math.Min(run.ClusterCount, initializedClusters - run.StartVcn);
            if (bitmap is null)
                return new(RecoveryState.Unavailable, "O mapa de alocação está indisponível.", content.Size);
            if (bitmap.HasAllocated((ulong)lcn, count, cancellationToken))
                return new(RecoveryState.Reallocated, "Pelo menos um cluster do conteúdo está marcado como ocupado.", content.Size);
        }

        return new(RecoveryState.FreeClusters,
            "Os clusters necessários estavam livres na consulta. A integridade do conteúdo original não pode ser confirmada.", content.Size);
    }

    private static MftEntry ReadEntry(MftScan scan, MftSlot slot, MftHeader header, NtfsClusterBitmap? bitmap,
        CancellationToken cancellationToken)
    {
        byte[] record = slot.Record!;
        List<string> warnings = [];
        var attributes = ReadSection("Atributos NTFS", MftRecordParser.ReadAttributes, record, [], warnings);
        var names = ReadSection("$FILE_NAME", MftRecordParser.ReadFileNames, record, [], warnings);
        var standard = ReadSection("$STANDARD_INFORMATION", MftRecordParser.ReadStandardInformation,
            record, null, warnings);
        var streams = ReadSection("$DATA", MftRecordParser.ReadDataStreams, record, [], warnings);
        RecoveryAssessment recovery;
        try
        {
            recovery = Assess(scan.OpenContent(slot), scan.Volume, bitmap, cancellationToken);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            recovery = new(RecoveryState.Unavailable, ex.Message);
        }

        return new MftEntry(slot.Number, header, names, standard, attributes, streams, warnings,
            recovery, recovery.IsEligible ? SHA256.HashData(record) : null);
    }

    private static T ReadSection<T>(string section, Func<byte[], T> read, byte[] record, T fallback,
        List<string> warnings)
    {
        try { return read(record); }
        catch (Exception ex) when (IsStorageError(ex))
        {
            warnings.Add($"{section} · {ex.Message}");
            return fallback;
        }
    }

    internal static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidDataException
            or OverflowException or NotSupportedException or InvalidOperationException;
}
