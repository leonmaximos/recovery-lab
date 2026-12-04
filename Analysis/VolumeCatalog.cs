using System.IO;

namespace RecoveryLab;

internal sealed record VolumeOption(char Letter, string DisplayName)
{
    internal RawDiskReader Open() => RawDiskReader.Open(Letter);
}

internal static class VolumeCatalog
{
    internal static IReadOnlyList<VolumeOption> GetNtfsVolumes()
    {
        List<VolumeOption> volumes = new();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady
                    || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                    continue;

                char letter = char.ToUpperInvariant(drive.Name[0]);
                string label = ReadLabel(drive);
                volumes.Add(new VolumeOption(letter, string.IsNullOrWhiteSpace(label)
                    ? $"{letter}: · Volume NTFS" : $"{letter}: · {label}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // O volume pode ter sido desconectado durante a consulta.
            }
        }

        return volumes.OrderBy(volume => volume.Letter).ToArray();
    }

    private static string ReadLabel(DriveInfo drive)
    {
        try
        {
            return drive.VolumeLabel;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
