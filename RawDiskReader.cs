using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RecoveryLab;

internal sealed class RawDiskReader : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint ShareReadWrite = 3;
    private const uint NoBuffering = 0x20000000;
    private const uint ReserveAndCommit = 0x3000;
    private const uint Release = 0x8000;
    private const uint PageReadWrite = 4;

    private readonly SafeFileHandle _handle;
    private IntPtr _alignedBuffer;
    private int _capacity;

    private RawDiskReader(SafeFileHandle handle, string volumeId)
    {
        _handle = handle;
        VolumeId = volumeId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFilePointerEx(SafeFileHandle handle, long offset, IntPtr newPosition, uint origin);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, int count, out int read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protection);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFree(IntPtr address, nuint size, uint type);

    internal string VolumeId { get; }

    internal static RawDiskReader Open(char volumeLetter)
    {
        if (!char.IsAsciiLetter(volumeLetter))
            throw new ArgumentException("A letra do volume é inválida.", nameof(volumeLetter));

        string volumeId = WindowsVolume.GetId($@"{char.ToUpperInvariant(volumeLetter)}:\");
        var handle = WindowsVolume.OpenHandle(volumeId.TrimEnd('\\'), GenericRead, ShareReadWrite, NoBuffering);
        return new RawDiskReader(handle, volumeId);
    }

    internal byte[] ReadBytes(long offset, int count)
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        if (count <= 0 || offset < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count > _capacity)
        {
            IntPtr newBuffer = VirtualAlloc(IntPtr.Zero, (nuint)count, ReserveAndCommit, PageReadWrite);
            if (newBuffer == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            FreeBuffer();
            _alignedBuffer = newBuffer;
            _capacity = count;
        }

        if (!SetFilePointerEx(_handle, offset, IntPtr.Zero, 0) ||
            !ReadFile(_handle, _alignedBuffer, count, out int read, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (read != count)
            throw new EndOfStreamException();

        byte[] buffer = new byte[count];
        Marshal.Copy(_alignedBuffer, buffer, 0, count);
        return buffer;
    }

    private void FreeBuffer()
    {
        if (_alignedBuffer != IntPtr.Zero)
        {
            VirtualFree(_alignedBuffer, 0, Release);
            _alignedBuffer = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        FreeBuffer();
        _handle.Dispose();
    }
}

internal static class WindowsVolume
{
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeName(string root, StringBuilder output, int outputSize);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPath(SafeFileHandle handle, StringBuilder output, int outputSize, uint flags);

    internal static string GetId(string mountPoint)
    {
        var output = new StringBuilder(64);
        if (!GetVolumeName(mountPoint, output, output.Capacity))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return output.ToString();
    }

    internal static SafeFileHandle OpenHandle(string path, uint access, uint share, uint flags)
    {
        var handle = CreateFile(path, access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;

        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    internal static (string Path, string VolumeId) ResolveDirectory(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        uint length = GetFinalPath(handle, buffer, buffer.Capacity, 1); // VOLUME_NAME_GUID
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPath(handle, buffer, buffer.Capacity, 1);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw new IOException("Não foi possível resolver o volume de destino.", new Win32Exception(Marshal.GetLastWin32Error()));

        string path = buffer.ToString();
        int endOfId = path.IndexOf(@"}\", StringComparison.Ordinal);
        if (!path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || endOfId < 0)
            throw new IOException("Escolha uma pasta em outro volume local.");

        return (path, path[..(endOfId + 2)]);
    }
}
