using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Reepax.Services.Storage;

internal static class RelocationFileAccess
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenExisting = 3;
    private const uint OpenDirectory = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint ReadFlags = (uint)(FileOptions.Asynchronous | FileOptions.SequentialScan) | OpenReparsePoint;
    private const int FileDispositionInfo = 4;
    private const int FileRenameInfo = 3;

    internal sealed class SourceLease(FileStream stream, bool canDelete) : IDisposable
    {
        internal FileStream Stream { get; } = stream;
        internal bool CanDelete => canDelete;

        internal bool TryDelete()
        {
            if (!canDelete) return false;
            var disposition = new FileDisposition { DeleteFile = 1 };
            return SetFileInformationByHandle(Stream.SafeFileHandle, FileDispositionInfo, ref disposition, 1);
        }

        internal void MoveTo(string destination)
        {
            if (!canDelete) throw new IOException("The source file cannot be renamed.");
            Rename(Stream.SafeFileHandle, destination);
        }

        public void Dispose() => Stream.Dispose();
    }

    internal static SourceLease OpenSource(string path)
    {
        var nativePath = NativePath(path);
        var handle = CreateFileW(nativePath, GenericRead | DeleteAccess, FileShare.Read, 0, OpenExisting, ReadFlags, 0);
        bool canDelete = !handle.IsInvalid;
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is not (5 or 32)) throw Failure("The source file could not be protected for relocation.", error);
            // Existing readers may allow copying but not deletion; preserve that cleanup-warning path.
            handle = CreateFileW(nativePath, GenericRead, FileShare.Read, 0, OpenExisting, ReadFlags, 0);
            if (handle.IsInvalid)
            {
                error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw Failure("The source file could not be protected for relocation.", error);
            }
        }
        try { return new SourceLease(new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: true), canDelete); }
        catch { handle.Dispose(); throw; }
    }

    internal static FileStream OpenForUpdate(string path)
    {
        var handle = CreateFileW(NativePath(path), GenericRead | GenericWrite, FileShare.Read,
            0, OpenExisting, OpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw Failure("The file could not be opened for updating.", error);
        }
        try { return new FileStream(handle, FileAccess.ReadWrite); }
        catch { handle.Dispose(); throw; }
    }

    internal static bool TryCreateHardLink(string source, string target) =>
        CreateHardLinkW(NativePath(target), NativePath(source), 0);

    internal static bool CanCreateChild(string directory, bool subdirectory)
    {
        const uint addFile = 0x0002, addSubdirectory = 0x0004;
        using var handle = CreateFileW(NativePath(directory), subdirectory ? addSubdirectory : addFile,
            FileShare.ReadWrite | FileShare.Delete, 0, OpenExisting, OpenDirectory, 0);
        return !handle.IsInvalid;
    }

    internal static void RenameDirectoryCase(string source, string destination)
    {
        using var handle = CreateFileW(NativePath(source), DeleteAccess, FileShare.ReadWrite | FileShare.Delete,
            0, OpenExisting, OpenDirectory | OpenReparsePoint, 0);
        if (handle.IsInvalid)
            throw Failure("The directory could not be opened for renaming.", Marshal.GetLastWin32Error());
        Rename(handle, destination);
    }

    private static void Rename(SafeFileHandle handle, string destination)
    {
        byte[] name = Encoding.Unicode.GetBytes(Path.GetFullPath(destination) + '\0');
        int nameLengthOffset = 2 * IntPtr.Size;
        int nameOffset = nameLengthOffset + sizeof(int);
        int size = nameOffset + name.Length;
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteIntPtr(buffer, 0, 0);
            Marshal.WriteIntPtr(buffer, IntPtr.Size, 0);
            Marshal.WriteInt32(buffer, nameLengthOffset, name.Length - sizeof(char));
            Marshal.Copy(name, 0, buffer + nameOffset, name.Length);
            if (!SetFileInformationByHandle(handle, FileRenameInfo, buffer, size))
                throw Failure("The source could not be renamed.", Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string NativePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? fullPath
            : fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    private static IOException Failure(string message, int error) => new(message, new Win32Exception(error));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition { public byte DeleteFile; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string source, nint security);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref FileDisposition information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        nint information, int size);
}
