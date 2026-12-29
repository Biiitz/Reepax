using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Reepax.Services;
using Reepax.Services.SystemIntegration;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

internal static partial class WindowDownloadFlowWorker
{
    private static async Task CheckTaskbarIconAsync()
    {
        var main = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
        var reference = new Window { Icon = main.Icon, ShowInTaskbar = false };
        try
        {
            main.Show();
            await IdleAsync();
            Assert.NotNull(main.Icon);
            var primary = new WindowInteropHelper(main).Handle;
            var secondary = new WindowInteropHelper(reference).EnsureHandle();
            await CheckPreviewIconsAsync(primary, secondary);

            ThemeService.Instance.SelectTheme(ThemeCatalog.MacOSId, save: false);
            ((MainViewModel)main.DataContext).MinimizeToTrayOnClose = true;
            main.Close();
            await IdleAsync();
            Assert.False(main.IsVisible);
            TrayIconService.Instance.RestoreMainWindow();
            await IdleAsync();
            Assert.True(main.IsVisible);
            await CheckPreviewIconsAsync(new WindowInteropHelper(main).Handle, secondary);
        }
        finally
        {
            reference.Close();
            if (main.IsLoaded) main.ForceExit();
        }
    }

    private static async Task CheckPreviewIconsAsync(nint primary, nint secondary)
    {
        const int getIcon = 0x007F;
        static byte[] Pixels(nint icon)
        {
            Assert.NotEqual(nint.Zero, icon);
            var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var data = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(data, bitmap.PixelWidth * 4, 0);
            return data;
        }

        foreach (int kind in new[] { 0, 1, 2 }) // ICON_SMALL, ICON_BIG, ICON_SMALL2
        {
            // The caption queries locally, while the taskbar requests icons from another thread.
            Assert.Equal(nint.Zero, SendMessage(primary, getIcon, kind, 0));
            foreach (int dpi in new[] { 0, 96 }) // Hover previews can omit the DPI.
            {
                var reference = Pixels(SendMessage(secondary, getIcon, kind, dpi));
                var icon = await Task.Run(() => SendMessage(primary, getIcon, kind, dpi));
                Assert.Equal(reference, Pixels(icon));
            }
        }
    }
}
