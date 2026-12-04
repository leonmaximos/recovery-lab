using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace RecoveryLab;

internal static class RecoveryService
{
    internal static void ValidateDestination(string destination, string sourceVolumeId)
    {
        using var folder = OpenDestination(destination);
        _ = ResolveDestination(folder, sourceVolumeId);
    }

    private static SafeFileHandle OpenDestination(string destination) =>
        WindowsVolume.OpenHandle(Path.GetFullPath(destination), 0, 3, 0x02000000);

    private static string ResolveDestination(SafeFileHandle folder, string sourceVolumeId)
    {
        var target = WindowsVolume.ResolveDirectory(folder);
        if (target.VolumeId.Equals(sourceVolumeId, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Essa pasta fica no volume de origem. Escolha outra partição ou um pendrive para evitar sobrescrever dados que ainda podem ser recuperados.");

        return target.Path;
    }

    internal static string Recover(VolumeOption volume, ScanResult result, MftEntry entry, string destination,
        IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var folder = OpenDestination(destination);
        string target = ResolveDestination(folder, result.VolumeId);
        using var source = volume.Open();
        if (!source.VolumeId.Equals(result.VolumeId, StringComparison.OrdinalIgnoreCase))
            throw new IOException("O volume selecionado mudou. Faça uma nova análise.");

        MftScan scan = MftScan.Open(source.ReadBytes);
        if (scan.Volume.Serial != result.Volume.Serial)
            throw new IOException("A identidade do volume mudou. Faça uma nova análise.");

        var content = Recheck(scan, entry, cancellationToken);
        string name = SafeName(entry.DisplayName, entry.Number);
        string savedName = SaveFile(content, target, name, () =>
        {
            var refreshed = Recheck(MftScan.Open(source.ReadBytes), entry, cancellationToken);
            if (content.Size != refreshed.Size || content.Initialized != refreshed.Initialized ||
                (content.Map is not null && !(refreshed.Map?.Runs.SequenceEqual(content.Map.Runs) ?? false)))
                throw new IOException("O mapa do arquivo mudou durante a recuperação.");
        }, progress, cancellationToken);
        return Path.Combine(destination, savedName);
    }

    internal static string SaveFile(NtfsContent content, string destination, string name, Action validate,
        IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string temp = Path.Combine(destination, $".recoverylab-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                CopyContent(content, output, progress, cancellationToken);
                output.Flush(flushToDisk: true);
            }

            validate();
            cancellationToken.ThrowIfCancellationRequested();
            string savedName = MoveToAvailableName(temp, destination, name);
            created = false;
            return savedName;
        }
        finally
        {
            if (created)
                File.Delete(temp);
        }
    }

    internal static void CopyContent(NtfsContent content, Stream output, IProgress<ScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        const int BlockSize = 1024 * 1024;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        progress?.Report(new ScanProgress(0, content.Size));
        for (long position = 0; position < content.Size;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(BlockSize, content.Size - position);
            output.Write(content.Read(position, count));
            position += count;
            if (progress is not null && (timer.ElapsedMilliseconds >= 100 || position == content.Size))
            {
                progress.Report(new ScanProgress(position, content.Size));
                timer.Restart();
            }
        }
    }

    private static NtfsContent Recheck(MftScan scan, MftEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var slot = scan.ReadRecord(entry.Number);
        if (entry.Fingerprint is null || slot.Record is not byte[] record ||
            slot.Header is not { InUse: false, IsDirectory: false, BaseReference: 0 } ||
            !SHA256.HashData(record).AsSpan().SequenceEqual(entry.Fingerprint))
            throw new IOException("O registro do arquivo mudou. Faça uma nova análise.");

        var content = scan.OpenContent(slot);
        NtfsClusterBitmap? bitmap = content.Map?.Runs.Any(run => run.StartLcn is not null &&
            run.StartVcn * (ulong)scan.Volume.ClusterSize < (ulong)content.Initialized) == true
            ? new NtfsClusterBitmap(scan) : null;
        var assessment = MftAnalysisService.Assess(content, scan.Volume, bitmap, cancellationToken);
        if (!assessment.IsEligible)
            throw new IOException(assessment.Detail);

        return content;
    }

    internal static string SafeName(string name, long number)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string clean = string.Concat(name.Select(character => invalid.Contains(character) ? '_' : character))
            .Trim().TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(clean))
            return $"Recuperado_{number}.bin";

        string stem = clean.Split('.', 2)[0].TrimEnd();
        bool device = stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "123456789¹²³".Contains(stem[3]));
        if (device)
            clean = "_" + clean;
        if (clean.Length <= 220)
            return clean;

        string extension = Path.GetExtension(clean);
        if (extension.Length > 24)
            extension = "";
        int last = 220 - extension.Length;
        if (char.IsHighSurrogate(clean[last - 1]))
            last--;
        return clean[..last].TrimEnd(' ', '.') + extension;
    }

    private static string MoveToAvailableName(string temporary, string directory, string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        for (int suffix = 0; ; suffix++)
        {
            string savedName = suffix == 0 ? name : $"{stem}_{suffix}{extension}";
            string output = Path.Combine(directory, savedName);
            try
            {
                File.Move(temporary, output, overwrite: false);
                return savedName;
            }
            catch (IOException) when (File.Exists(output) || Directory.Exists(output))
            {
                // O nome pode ter sido ocupado desde a última verificação.
            }
        }
    }
}
