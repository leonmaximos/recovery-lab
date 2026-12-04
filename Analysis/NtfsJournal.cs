using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RecoveryLab;

internal sealed record JournalEvent(DirectoryReference File, DirectoryReference Parent, string Name, long Usn,
    uint Reason, DateTime? TimestampUtc);

internal static class NtfsJournal
{
    internal const uint Deleted = 0x00000200;
    internal const uint OldName = 0x00001000;
    internal const uint NewName = 0x00002000;
    internal const uint Close = 0x80000000;
    private const uint QueryJournal = 0x000900F4;
    private const uint ReadJournal = 0x000900BB;
    private const int ErrorMoreData = 234;
    private const ulong RecordMask = 0x0000FFFFFFFFFFFF;

    internal static IEnumerable<JournalEvent> Read(string volumeId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var volume = WindowsVolume.OpenHandle(volumeId.TrimEnd('\\'), 0x80000000, 3, 0);
        byte[] journal = new byte[80];
        int queried = Control(volume, QueryJournal, [], journal);
        if (queried < 32)
            throw new InvalidDataException("O cabeçalho do diário USN está incompleto.");

        long start = Math.Max(BinaryPrimitives.ReadInt64LittleEndian(journal.AsSpan(8)),
            BinaryPrimitives.ReadInt64LittleEndian(journal.AsSpan(24)));
        long end = BinaryPrimitives.ReadInt64LittleEndian(journal.AsSpan(16));
        if (start < 0 || end < start)
            throw new InvalidDataException("O diário USN informou um intervalo inválido.");

        byte[] input = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8), OldName | NewName | Deleted);
        journal.AsSpan(0, 8).CopyTo(input.AsSpan(32)); // ID do diário USN
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(40), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(input.AsSpan(42), 2);
        byte[] output = new byte[1024 * 1024];

        while (start < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt64LittleEndian(input, start);
            int length = Control(volume, ReadJournal, input, output);
            if (length < 8)
                throw new InvalidDataException("O diário USN devolveu um bloco incompleto.");

            for (int offset = 8; offset < length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = ReadEvent(output, length, ref offset);
                if (entry is not null && entry.Usn < end)
                    yield return entry;
            }

            long next = BinaryPrimitives.ReadInt64LittleEndian(output);
            if (next <= start)
                yield break;
            start = next;
        }
    }

    internal static JournalEvent? ReadEvent(byte[] output, int length, ref int offset)
    {
        ReadOnlySpan<byte> bytes = output.AsSpan(offset, length - offset);
        if (bytes.Length < 8)
            throw new InvalidDataException("O registro do diário USN está truncado.");

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (size < 8 || size > bytes.Length || size % 8 != 0)
            throw new InvalidDataException("O tamanho do registro do diário USN é inválido.");
        offset += (int)size;
        if (BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]) != 2)
            return null;
        if (size < 60)
            throw new InvalidDataException("O registro USN v2 está incompleto.");

        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[56..]);
        var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(bytes[58..]);
        if (nameOffset < 60 || nameOffset > size || nameLength % 2 != 0 || nameLength > size - nameOffset)
            throw new InvalidDataException("O nome em um registro USN v2 é inválido.");

        ulong fileTime = BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]);
        return new JournalEvent(
            Reference(BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..])),
            Reference(BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..])),
            Encoding.Unicode.GetString(bytes.Slice(nameOffset, nameLength)),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[40..]),
            fileTime == 0 ? null : MftRecordParser.ReadNtfsTime(fileTime));
    }

    private static DirectoryReference Reference(ulong value) => new(value & RecordMask, (ushort)(value >> 48));

    private static int Control(SafeFileHandle volume, uint code, byte[] input, byte[] output)
    {
        if (DeviceIoControl(volume, code, input, input.Length, output, output.Length, out int count, IntPtr.Zero))
            return count;

        int error = Marshal.GetLastWin32Error();
        if (code == ReadJournal && error == ErrorMoreData && count > 8)
            return count;
        throw new Win32Exception(error);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, [In] byte[] input,
        int inputSize, [Out] byte[] output, int outputSize, out int bytesReturned, IntPtr overlapped);
}
