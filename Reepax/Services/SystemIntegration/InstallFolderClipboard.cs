using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Reepax.Services.SystemIntegration;

internal interface IInstallFolderClipboard
{
    uint Sequence { get; }
    bool TryOpen();
    bool SetText(string text);
    void Close();
}

// Open once per attempt so the sequence check and the write share the same lock.
internal sealed class InstallFolderClipboard : IInstallFolderClipboard
{
    internal static readonly InstallFolderClipboard Instance = new();
    public uint Sequence => ClipboardMonitorService.GetClipboardSequenceNumber();

    public bool TryOpen()
    {
        var app = Application.Current;
        if (app == null || app.Dispatcher.HasShutdownStarted) return false;
        var owner = app.Dispatcher.Invoke(() => app.MainWindow is { IsLoaded: true } window
            ? new WindowInteropHelper(window).Handle : IntPtr.Zero);
        return owner != IntPtr.Zero && OpenClipboard(owner);
    }

    public void Close() => CloseClipboard();

    public bool SetText(string text)
    {
        const uint GMEM_MOVEABLE = 0x0002, CF_UNICODETEXT = 13;
        var chars = (text + '\0').ToCharArray();
        var memory = GlobalAlloc(GMEM_MOVEABLE, (nuint)chars.Length * sizeof(char));
        if (memory == IntPtr.Zero) return false;
        try
        {
            var data = GlobalLock(memory);
            if (data == IntPtr.Zero) return false;
            try { Marshal.Copy(chars, 0, data, chars.Length); }
            finally { GlobalUnlock(memory); }

            if (!EmptyClipboard() || SetClipboardData(CF_UNICODETEXT, memory) == IntPtr.Zero)
                return false;
            // Windows owns the memory after a successful transfer.
            memory = IntPtr.Zero;
            ClipboardMonitorService.RegisterInternalCopy(text, Sequence);
            return true;
        }
        finally
        {
            if (memory != IntPtr.Zero) GlobalFree(memory);
        }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
}
