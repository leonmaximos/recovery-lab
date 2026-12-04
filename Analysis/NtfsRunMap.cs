using System.IO;

namespace RecoveryLab;

internal sealed class NtfsRunMap(NtfsVolume volume, Func<long, int, byte[]> readBytes)
{
    private readonly List<NtfsDataRun> _runs = [];
    private ulong _nextVcn;

    internal IReadOnlyList<NtfsDataRun> Runs => _runs;
    internal long MappedBytes => checked((long)_nextVcn * volume.ClusterSize);

    internal void AddExtent(NtfsDataStream extent, bool allowSparse)
    {
        if ((extent.Flags & 0x4001) != 0)
            throw new NotSupportedException("Dados compactados ou criptografados não são suportados.");
        if (extent.IsResident || extent.StartVcn != _nextVcn || extent.EndVcn is not ulong end || extent.Runs.Count == 0)
            throw new InvalidDataException("A lista de extents NTFS tem uma lacuna ou sobreposição.");

        ulong next = _nextVcn;
        foreach (var run in extent.Runs)
        {
            if (run.StartVcn != next || run.ClusterCount == 0 ||
                (run.StartLcn is long lcn
                    ? lcn < 0 || (ulong)lcn >= volume.TotalClusters || run.ClusterCount > volume.TotalClusters - (ulong)lcn
                    : !allowSparse))
                throw new InvalidDataException("Um trecho NTFS aponta para clusters inválidos.");

            next = checked(next + run.ClusterCount);
        }

        if (end != next - 1 || next > (ulong)(long.MaxValue / volume.ClusterSize))
            throw new InvalidDataException("A extensão NTFS não corresponde ao intervalo declarado.");

        _runs.AddRange(extent.Runs);
        _nextVcn = next;
    }

    internal byte[] Read(long offset, int count)
    {
        if (offset < 0 || count < 0 || offset > MappedBytes - count)
            throw new InvalidDataException("O trecho solicitado está fora dos extents conhecidos.");

        byte[] bytes = new byte[count];
        int written = 0;
        int runIndex = count == 0 ? _runs.Count : FindRun((ulong)(offset / volume.ClusterSize));
        for (; written < count; runIndex++)
        {
            var run = _runs[runIndex];
            long position = offset + written;
            long withinRun = position - checked((long)run.StartVcn * volume.ClusterSize);
            int take = (int)Math.Min(count - written, checked((long)run.ClusterCount * volume.ClusterSize) - withinRun);
            if (run.StartLcn is long lcn)
            {
                long physical = checked(lcn * volume.ClusterSize + withinRun);
                int skip = (int)(physical % volume.BytesPerSector);
                int alignedCount = checked(((skip + take + volume.BytesPerSector - 1) / volume.BytesPerSector) * volume.BytesPerSector);
                byte[] chunk = readBytes(physical - skip, alignedCount);
                if (chunk.Length != alignedCount)
                    throw new EndOfStreamException();
                chunk.AsSpan(skip, take).CopyTo(bytes.AsSpan(written));
            }
            written += take;
        }

        return bytes;
    }

    private int FindRun(ulong vcn)
    {
        int first = 0;
        int last = _runs.Count - 1;
        while (first <= last)
        {
            int middle = first + (last - first) / 2;
            var run = _runs[middle];
            if (vcn < run.StartVcn)
                last = middle - 1;
            else if (vcn >= run.StartVcn + run.ClusterCount)
                first = middle + 1;
            else
                return middle;
        }
        throw new InvalidDataException("VCN ausente no mapa NTFS.");
    }
}

internal sealed record NtfsContent(long Size, long Initialized, byte[]? Resident, NtfsRunMap? Map)
{
    internal byte[] Read(long offset, int count)
    {
        if (offset < 0 || count < 0 || offset > Size - count)
            throw new InvalidDataException("O trecho solicitado está fora do tamanho lógico.");

        if (Resident is not null)
            return Resident.AsSpan(checked((int)offset), count).ToArray();

        int valid = (int)Math.Clamp(Initialized - offset, 0, count);
        if (valid == 0)
            return new byte[count];

        byte[] data = Map!.Read(offset, valid);
        if (valid != count)
            Array.Resize(ref data, count);
        return data;
    }
}
