using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Reepax.Services.Download;

internal static class SegmentAllocation
{
    private const uint SetSparse = 0x900C4;
    private const uint SetZeroData = 0x980C8;
    private const uint QueryAllocatedRanges = 0x940CF;
    private const int IoPending = 997;

    // Only the exclusive CreateNew path may initialize holes. Never run this on a resume.
    internal static void InitializeNew(FileStream file, long length)
    {
        if (file.Length != 0) throw new IOException("New partial file is not empty.");
        file.SetLength(length);
        if (length < 64L * 1024 * 1024 || !OperatingSystem.IsWindows()) return;
        if ((File.GetAttributes(file.SafeFileHandle) &
            (FileAttributes.Compressed | FileAttributes.Encrypted | FileAttributes.ReparsePoint)) != 0) return;
        if (!HasHeadroom(file.Name, length)) return;

        // A first write far into a dense file can block every range while the gap is zeroed.
        if (Control(file.SafeFileHandle, SetSparse, 1))
            Control(file.SafeFileHandle, SetZeroData, length);
    }

    private static bool HasHeadroom(string path, long length)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || root[1] != ':') return false;
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS" ||
                drive.AvailableFreeSpace < Math.Max(length, 5L * 1024 * 1024 * 1024)) return false;
            for (var dir = Directory.GetParent(path); dir != null; dir = dir.Parent)
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static void Finish(SafeFileHandle file, long length)
    {
        // Never clear the sparse attribute while any unallocated region remains.
        if (length > 0 && OperatingSystem.IsWindows() &&
            (File.GetAttributes(file) & FileAttributes.SparseFile) != 0 &&
            Control(file, QueryAllocatedRanges, length))
            Control(file, SetSparse, 0);
    }

    private static bool Control(SafeFileHandle file, uint code, long value)
    {
        using var completed = new ManualResetEvent(false);
        int size = Marshal.SizeOf<NativeOverlapped>();
        byte[] storage = GC.AllocateArray<byte>(size + 32, pinned: true);
        nint operation = Marshal.UnsafeAddrOfPinnedArrayElement(storage, 0);
        try
        {
            // The low bit routes completion to this event only, outside the stream's completion port.
            var overlapped = new NativeOverlapped { EventHandle = completed.SafeWaitHandle.DangerousGetHandle() | 1 };
            Marshal.StructureToPtr(overlapped, operation, false);
            nint input = operation + size;
            nint output = input + 16;
            if (code == SetSparse) Marshal.WriteByte(input, (byte)value);
            else Marshal.WriteInt64(input, 8, value); // [0, length)
            bool query = code == QueryAllocatedRanges;
            if (!DeviceIoControl(file, code, input, code == SetSparse ? 1u : 16u,
                    query ? output : 0, query ? 16u : 0u, out uint returned, operation) &&
                (Marshal.GetLastWin32Error() != IoPending || !GetOverlappedResult(file, operation, out returned, true)))
                return false;
            return !query || (returned == 16 && Marshal.ReadInt64(output) == 0 && Marshal.ReadInt64(output, 8) >= value);
        }
        finally { GC.KeepAlive(storage); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, uint inputSize,
        nint output, uint outputSize, out uint bytes, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle handle, nint overlapped, out uint bytes, bool wait);
}
