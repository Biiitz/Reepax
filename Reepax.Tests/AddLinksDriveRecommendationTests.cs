using System.Collections.Concurrent;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.Views;
using Xunit;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddLinksDialog_RefinesOnlyTheCurrentDriveHintUntilClosed(bool edit)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var detector = typeof(DriveHardwareDetector);
            var cache = (ConcurrentDictionary<string, DriveStorageType>)detector.GetField("_cache", flags)!.GetValue(null)!;
            var detected = detector.GetField(nameof(DriveHardwareDetector.DriveTypeDetected), flags)!;
            Delegate[] Listeners() => ((Delegate?)detected.GetValue(null))?.GetInvocationList() ?? [];
            var previousListeners = Listeners();
            var previousDrives = cache.Where(pair => pair.Key is "Q:" or "R:").ToArray();
            var settings = SettingsService.Instance.Settings;
            var previousSettings = (settings.DefaultDownloadDirectory, settings.AddLinksWindowLeft,
                settings.AddLinksWindowTop, settings.AddLinksWindowWidth, settings.AddLinksWindowHeight,
                settings.IsAddLinksWindowMaximized, Application.Current.ShutdownMode);
            AddLinksDialog? dialog = null;
            try
            {
                Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                settings.DefaultDownloadDirectory = @"Q:\Downloads";
                settings.AddLinksWindowLeft = settings.AddLinksWindowTop = null;
                settings.IsAddLinksWindowMaximized = false;
                cache["Q:"] = cache["R:"] = DriveStorageType.SataSsd;
                dialog = edit
                    ? new AddLinksDialog(new DownloadPackage { Name = "Example", SaveDirectory = @"q:\Example" })
                    : new AddLinksDialog("https://example.invalid/sample.zip");
                if (!edit) dialog.DownloadPathTextBox.Clear();
                dialog.AutoExtractCheckBox.IsChecked = true;
                dialog.LowResourceCheckBox.IsChecked = true;
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = dialog.Top = -10000;
                dialog.ShowActivated = dialog.ShowInTaskbar = false;
                dialog.Show();
                void Flush() => dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Flush();
                Assert.True(dialog.IsLoaded);
                Assert.True(dialog.LowResourceCheckBox.IsEnabled);
                Assert.Equal(Visibility.Visible, dialog.RecommendedText.Visibility);

                // Replay the detector's cache update and notification without notifying unrelated windows.
                var handlers = Listeners().Except(previousListeners).Cast<Action<string, DriveStorageType>>().ToArray();
                void Refine(string drive, DriveStorageType type) => Assert.True(Task.Run(() =>
                {
                    Assert.False(dialog.Dispatcher.CheckAccess());
                    cache[drive] = type;
                    foreach (var handler in handlers) handler(drive, type);
                }).Wait(TimeSpan.FromSeconds(5)));

                Refine("Q:", DriveStorageType.NvmeM2Ssd);
                Flush();
                Assert.Equal(Visibility.Collapsed, dialog.RecommendedText.Visibility);
                Assert.True(dialog.LowResourceCheckBox.IsChecked);
                Assert.Single(handlers);

                dialog.LowResourceCheckBox.IsChecked = false;
                Refine("Q:", DriveStorageType.Hdd);
                Flush();
                Assert.Equal(Visibility.Visible, dialog.RecommendedText.Visibility);
                Assert.False(dialog.LowResourceCheckBox.IsChecked);

                Refine("Q:", DriveStorageType.NvmeM2Ssd);
                dialog.DownloadPathTextBox.Text = @"R:\Other";
                Flush();
                Assert.Equal(Visibility.Visible, dialog.RecommendedText.Visibility);

                // Close before the queued refresh, then deliver an already captured callback.
                Refine("R:", DriveStorageType.NvmeM2Ssd);
                dialog.Close();
                Assert.Empty(Listeners().Except(previousListeners));
                Refine("R:", DriveStorageType.NvmeM2Ssd);
                Flush();
                Assert.Equal(Visibility.Visible, dialog.RecommendedText.Visibility);
                Assert.False(dialog.LowResourceCheckBox.IsChecked);
            }
            finally
            {
                if (dialog?.IsVisible == true) dialog.Close();
                cache.TryRemove("Q:", out _);
                cache.TryRemove("R:", out _);
                foreach (var pair in previousDrives) cache[pair.Key] = pair.Value;
                (settings.DefaultDownloadDirectory, settings.AddLinksWindowLeft, settings.AddLinksWindowTop,
                    settings.AddLinksWindowWidth, settings.AddLinksWindowHeight, settings.IsAddLinksWindowMaximized,
                    Application.Current.ShutdownMode) = previousSettings;
            }
        });
    }
}
