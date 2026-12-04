using System.Buffers.Binary;
using System.IO;

namespace RecoveryLab;

internal sealed record NtfsVolume(string OemId, ushort BootSignature, ulong TotalSectors,
    int BytesPerSector, int SectorsPerCluster, long ClusterSize, int RecordSize,
    ulong MftStartCluster, ulong MftMirrorCluster, long MftOffset, ulong Serial)
{
    internal ulong TotalClusters => TotalSectors / (ulong)SectorsPerCluster;
}

internal sealed record MftHeader(ushort Sequence, ushort HardLinks, ushort Flags, uint UsedSize,
    uint AllocatedSize, ulong BaseReference)
{
    public bool InUse => (Flags & 0x0001) != 0;
    public bool IsDirectory => (Flags & 0x0002) != 0;
}

internal sealed record MftSlot(long Number, byte[]? Record, MftHeader? Header, string? FixupError);
internal readonly record struct AttributeExtent(ulong Vcn, long RecordNumber, ushort Sequence);

internal sealed class MftScan
{
    private const long RecordMask = 0x0000FFFFFFFFFFFFL;
    private readonly Func<long, int, byte[]> _readBytes;
    private readonly NtfsContent _mft;
    internal NtfsVolume Volume { get; }
    internal long RecordCount => _mft.Size / Volume.RecordSize;
    internal long MftSize => _mft.Size;

    private MftScan(NtfsVolume volume, Func<long, int, byte[]> readBytes)
    {
        Volume = volume;
        _readBytes = readBytes;
        var first = Decode(0, ReadExactly(volume.MftOffset, volume.RecordSize));
        if (first.Header is not { InUse: true, BaseReference: 0 } || first.Record is null)
            throw new InvalidDataException("O registro inicial da MFT não pôde ser validado.");

        _mft = OpenContent(first, null, allowSparse: true);
        if (_mft.Map is null || _mft.Size % volume.RecordSize != 0 ||
            _mft.Initialized % volume.RecordSize != 0 || _mft.Initialized < 16L * volume.RecordSize)
            throw new InvalidDataException("O tamanho da MFT não corresponde a uma sequência de registros NTFS.");
    }

    internal static MftScan Open(Func<long, int, byte[]> readBytes)
    {
        // Os campos ocupam 512 bytes. A leitura de 4 KiB atende também aos volumes 4Kn.
        byte[] boot = readBytes(0, 4096);
        if (boot.Length != 4096)
            throw new EndOfStreamException();
        ushort signature = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(510));
        if (!boot.AsSpan(3, 8).SequenceEqual("NTFS    "u8) || signature != 0xAA55)
            throw new InvalidDataException("O setor de inicialização não contém uma assinatura NTFS válida.");

        int sector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(11));
        int encoded = boot[13];
        int sectors = encoded is >= 244 and <= 255 ? 1 << (256 - encoded) : encoded;
        sbyte clustersPerRecord = unchecked((sbyte)boot[64]);
        if (sector is not (512 or 1024 or 2048 or 4096) || sectors == 0 ||
            (sectors & (sectors - 1)) != 0 || clustersPerRecord is 0 or < -31)
            throw new InvalidDataException("A geometria NTFS é inválida ou incompatível.");

        long clusterSize = (long)sector * sectors;
        long recordSize = clustersPerRecord > 0 ? clustersPerRecord * clusterSize : 1L << -clustersPerRecord;
        if (recordSize < sector || recordSize > 1024 * 1024 || recordSize % sector != 0)
            throw new InvalidDataException("O tamanho do registro MFT é inválido ou incompatível.");

        ulong totalSectors = BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(40));
        ulong mftCluster = BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(48));
        ulong mirror = BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(56));
        ulong serial = BinaryPrimitives.ReadUInt64LittleEndian(boot.AsSpan(72));
        if (totalSectors > (ulong)(long.MaxValue / sector) || mftCluster >= totalSectors / (ulong)sectors)
            throw new InvalidDataException("O início da MFT está fora do volume.");

        var volume = new NtfsVolume("NTFS", signature, totalSectors, sector, sectors, clusterSize,
            (int)recordSize, mftCluster, mirror, checked((long)mftCluster * clusterSize), serial);
        if (volume.MftOffset > checked((long)totalSectors * sector) - recordSize)
            throw new InvalidDataException("O primeiro registro da MFT excede o tamanho do volume.");

        return new MftScan(volume, readBytes);
    }

    internal IEnumerable<MftSlot> Inspect(CancellationToken cancellationToken = default)
    {
        int size = Volume.RecordSize;
        int recordsPerBatch = Math.Max(1, (1024 * 1024) / size);
        for (long first = 0; first < RecordCount;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = (int)Math.Min(recordsPerBatch, RecordCount - first);
            byte[] batch = _mft.Read(checked(first * size), count * size);
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int offset = i * size;
                yield return batch.AsSpan(offset, 4).SequenceEqual("FILE"u8)
                    ? Decode(first + i, batch.AsSpan(offset, size).ToArray())
                    : new MftSlot(first + i, null, null, null);
            }
            first += count;
        }
    }

    internal MftSlot ReadRecord(long number) => Decode(number,
        _mft.Read(checked(number * Volume.RecordSize), Volume.RecordSize));

    internal NtfsContent OpenContent(MftSlot slot) => OpenContent(slot, _mft, allowSparse: true);

    private NtfsContent OpenContent(MftSlot slot, NtfsContent? mft, bool allowSparse)
    {
        if (slot.Record is not byte[] record || slot.Header is not MftHeader header || header.BaseReference != 0)
            throw new InvalidDataException("O registro-base do arquivo é inválido.");

        var streams = DefaultStreams(record);
        var primary = streams.SingleOrDefault(stream => stream.IsResident || stream.StartVcn == 0)
            ?? throw new NotSupportedException("O registro não contém o atributo $DATA principal.");
        if (primary.IsResident)
            return OpenResident(primary, record);

        var map = new NtfsRunMap(Volume, _readBytes);
        map.AddExtent(primary, allowSparse);
        var segments = new Dictionary<long, MftSlot> { [slot.Number] = slot };
        ulong ownReference = (ulong)slot.Number | ((ulong)header.Sequence << 48);

        foreach (var extent in ReadAttributeList(record))
        {
            if (extent.Vcn == 0)
                continue;

            if (!segments.TryGetValue(extent.RecordNumber, out MftSlot? segment))
            {
                long offset = checked(extent.RecordNumber * Volume.RecordSize);
                byte[] bytes = mft is not null
                    ? mft.Read(offset, Volume.RecordSize)
                    : map.Read(offset, Volume.RecordSize);
                segment = Decode(extent.RecordNumber, bytes);
                segments.Add(extent.RecordNumber, segment);
            }

            if (segment.Record is not byte[] extension || segment.Header is not MftHeader extensionHeader ||
                extensionHeader.Sequence != extent.Sequence || extensionHeader.InUse != header.InUse ||
                (extent.RecordNumber != slot.Number && extensionHeader.BaseReference != ownReference))
                throw new InvalidDataException("Uma extensão de dados não corresponde ao registro-base.");

            var data = DefaultStreams(extension).SingleOrDefault(stream => !stream.IsResident && stream.StartVcn == extent.Vcn)
                ?? throw new InvalidDataException("O extent indicado na lista de atributos não foi encontrado.");
            map.AddExtent(data, allowSparse);
        }

        return OpenMapped(primary, map);
    }

    private static NtfsDataStream[] DefaultStreams(byte[] record) => MftRecordParser.ReadDataStreams(record)
        .Where(stream => stream.Name is null).ToArray();

    private IReadOnlyList<AttributeExtent> ReadAttributeList(byte[] record)
    {
        var lists = MftRecordParser.ReadAttributeListStreams(record);
        if (lists.Count == 0)
            return [];
        if (lists.Count != 1)
            throw new NotSupportedException("Lista de atributos com múltiplas extensões não suportada.");

        var attribute = lists[0];
        NtfsContent content;
        if (attribute.IsResident)
        {
            content = OpenResident(attribute, record);
        }
        else
        {
            var map = new NtfsRunMap(Volume, _readBytes);
            map.AddExtent(attribute, allowSparse: false);
            content = OpenMapped(attribute, map);
        }

        if (content.Size > 64 * 1024 * 1024)
            throw new NotSupportedException("A lista de atributos é grande demais para ser validada.");

        byte[] list = content.Read(0, (int)content.Size);
        List<AttributeExtent> entries = [];
        for (int offset = 0; offset < list.Length;)
        {
            ReadOnlySpan<byte> entry = list.AsSpan(offset);
            if (entry.IndexOfAnyExcept((byte)0) < 0)
                break;
            if (entry.Length < 26)
                throw new InvalidDataException("Cabeçalho de lista de atributos incompleto.");

            ushort length = BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]);
            if (length < 26 || length > entry.Length || length % 8 != 0)
                throw new InvalidDataException("Entrada de lista de atributos inválida.");

            if (BinaryPrimitives.ReadUInt32LittleEndian(entry) == 0x80 && entry[6] == 0)
            {
                ulong vcn = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]);
                ulong reference = BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]);
                entries.Add(new AttributeExtent(vcn, (long)reference & RecordMask, (ushort)(reference >> 48)));
            }
            offset += length;
        }

        return entries.OrderBy(entry => entry.Vcn).ToArray();
    }

    private static NtfsContent OpenResident(NtfsDataStream primary, byte[] record)
    {
        if ((primary.Flags & 0x4001) != 0)
            throw new NotSupportedException("Dados compactados ou criptografados não são suportados.");

        int size = checked((int)primary.DataSize!.Value);
        return new NtfsContent(size, size, record.AsSpan(primary.ResidentOffset!.Value, size).ToArray(), null);
    }

    private static NtfsContent OpenMapped(NtfsDataStream primary, NtfsRunMap map)
    {
        if ((primary.Flags & 0x4001) != 0)
            throw new NotSupportedException("Dados compactados ou criptografados não são suportados.");
        if (primary.DataSize is not ulong size || primary.InitializedSize is not ulong initialized ||
            size > (ulong)map.MappedBytes || initialized > size)
            throw new InvalidDataException("Os extents não cobrem o tamanho lógico do arquivo.");

        return new NtfsContent((long)size, (long)initialized, null, map);
    }

    private MftSlot Decode(long number, byte[] record)
    {
        if (!record.AsSpan(0, 4).SequenceEqual("FILE"u8))
            return new MftSlot(number, null, null, null);

        try
        {
            byte[] corrected = MftRecordParser.ApplyUsaFixups(record, Volume.BytesPerSector);
            var header = new MftHeader(
                BinaryPrimitives.ReadUInt16LittleEndian(corrected.AsSpan(16)),
                BinaryPrimitives.ReadUInt16LittleEndian(corrected.AsSpan(18)),
                BinaryPrimitives.ReadUInt16LittleEndian(corrected.AsSpan(22)),
                BinaryPrimitives.ReadUInt32LittleEndian(corrected.AsSpan(24)),
                BinaryPrimitives.ReadUInt32LittleEndian(corrected.AsSpan(28)),
                BinaryPrimitives.ReadUInt64LittleEndian(corrected.AsSpan(32)));
            return new MftSlot(number, corrected, header, null);
        }
        catch (InvalidDataException ex)
        {
            return new MftSlot(number, null, null, ex.Message);
        }
    }

    private byte[] ReadExactly(long offset, int size)
    {
        byte[] data = _readBytes(offset, size);
        return data.Length == size ? data : throw new EndOfStreamException();
    }
}
