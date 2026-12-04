using System.IO;

namespace RecoveryLab;

internal sealed class NtfsClusterBitmap
{
    private const int PageSize = 64 * 1024;
    private readonly NtfsContent _content;
    private readonly Dictionary<long, byte[]> _pages = [];
    private readonly Queue<long> _pageOrder = [];

    internal NtfsClusterBitmap(MftScan scan)
    {
        var slot = scan.ReadRecord(6);
        if (slot.Header is not { InUse: true, IsDirectory: false, BaseReference: 0 } || slot.Record is null ||
            !MftRecordParser.ReadFileNames(slot.Record).Any(name => name.Name == "$Bitmap"))
            throw new InvalidDataException("O registro do mapa de alocação ($Bitmap) é inválido.");

        _content = scan.OpenContent(slot);
        if (_content.Initialized < (long)((scan.Volume.TotalClusters + 7) / 8) ||
            _content.Map?.Runs.Any(run => run.StartLcn is null) == true)
            throw new InvalidDataException("O mapa de alocação ($Bitmap) não cobre os clusters do volume.");
    }

    internal bool HasAllocated(ulong first, ulong count, CancellationToken cancellationToken)
    {
        while (count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long byteIndex = checked((long)(first / 8));
            long pageStart = byteIndex / PageSize * PageSize;
            byte[] page = ReadPage(pageStart);

            int within = (int)(byteIndex - pageStart);
            int firstBit = (int)(first % 8);
            int take = (int)Math.Min(count, (ulong)((page.Length - within) * 8 - firstBit));
            if (take <= 0)
                throw new InvalidDataException("Um cluster está fora do mapa de alocação.");

            int lastBit = firstBit + take - 1;
            int last = within + lastBit / 8;
            int lowMask = 0xff << firstBit;
            int highMask = (1 << (lastBit % 8 + 1)) - 1;
            if (last == within)
            {
                if ((page[within] & lowMask & highMask) != 0)
                    return true;
            }
            else if ((page[within] & lowMask) != 0 || (page[last] & highMask) != 0 ||
                page.AsSpan(within + 1, last - within - 1).IndexOfAnyExcept((byte)0) >= 0)
            {
                return true;
            }

            first += (ulong)take;
            count -= (ulong)take;
        }

        return false;
    }

    private byte[] ReadPage(long pageStart)
    {
        if (!_pages.TryGetValue(pageStart, out byte[]? page))
        {
            page = _content.Read(pageStart, (int)Math.Min(PageSize, _content.Size - pageStart));
            if (_pages.Count == 128)
                _pages.Remove(_pageOrder.Dequeue());
            _pages.Add(pageStart, page);
            _pageOrder.Enqueue(pageStart);
        }

        return page;
    }
}
