using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Storage;
using Xunit;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    [Fact]
    public void PackageColor_RecyclingAndHidingStopTransitionsWithoutLeakingThePreviousColor()
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            var app = Application.Current;
            var shutdown = app.ShutdownMode;
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var first = new DownloadPackage { MarkerColor = PackageColor.Orange };
            var marker = new PackageColorMarker { DataContext = first };
            marker.SetBinding(PackageColorMarker.MarkerColorProperty, new Binding(nameof(DownloadPackage.MarkerColor)));
            var host = new Window { Content = marker, Width = 280, Height = 90, Left = -10000, Top = -10000,
                ShowActivated = false, ShowInTaskbar = false };
            try
            {
                host.Show();
                host.UpdateLayout();
                Assert.False(marker.HasAnimatedProperties);
                Assert.Equal(BrushColor(PackageColor.Orange), marker.DisplayColor);
                first.MarkerColor = PackageColor.Green;
                first.MarkerColor = PackageColor.Blue;
                Assert.Equal(SystemParameters.ClientAreaAnimation, marker.HasAnimatedProperties);
                marker.DataContext = new DownloadPackage { MarkerColor = PackageColor.Pink };
                host.UpdateLayout();
                Assert.False(marker.HasAnimatedProperties);
                Assert.Equal(BrushColor(PackageColor.Pink), marker.DisplayColor);
                marker.DataContext = new DownloadPackage();
                host.UpdateLayout();
                Assert.False(marker.HasAnimatedProperties);
                Assert.Equal(0, marker.DisplayColor.A);
                marker.DataContext = first;
                host.UpdateLayout();
                first.MarkerColor = PackageColor.Violet;
                marker.Visibility = Visibility.Collapsed;
                Assert.False(marker.HasAnimatedProperties);
                Assert.Equal(BrushColor(PackageColor.Violet), marker.DisplayColor);
            }
            finally
            {
                host.Close();
                app.ShutdownMode = shutdown;
            }

            Color BrushColor(PackageColor color) => ((SolidColorBrush)marker.FindResource(PackageColorMarker.BrushKey(color))).Color;
        });
    }
}

public sealed class PackageColorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColorFollowsPackageThroughSaveReloadAndRemoval(bool history)
    {
        var root = Directory.CreateTempSubdirectory("PackageColor_");
        try
        {
            string path = Path.Combine(root.FullName, "downloads.json");
            var first = new DownloadPackage { Name = "First", SaveDirectory = root.FullName };
            var second = new DownloadPackage { Name = "Second", SaveDirectory = root.FullName };
            var packages = new[] { first, second };
            var export = PackageExportImportService.ExportToJson(second);
            using var storage = new DownloadPersistenceService(path);
            first.MarkerColor = PackageColor.Green;
            second.MarkerColor = PackageColor.Pink;
            Assert.Equal(export, PackageExportImportService.ExportToJson(second));
            Save(packages);
            using var reopened = new DownloadPersistenceService(path);
            var loaded = Load(reopened);
            Assert.Equal(new[] { first.Id, second.Id }, loaded.Select(p => p.Id));
            Assert.Equal(new[] { PackageColor.Green, PackageColor.Pink }, loaded.Select(p => p.MarkerColor));
            loaded[0].MarkerColor = PackageColor.None;
            Save(loaded.AsEnumerable().Reverse());
            Assert.Equal(new[] { PackageColor.Pink, PackageColor.None }, Load(reopened).Select(p => p.MarkerColor));
            string content = File.ReadAllText(history ? Path.Combine(root.FullName, "history.json") : path);
            Assert.True(SecureAppDataStorage.IsEncrypted(content));
            Assert.DoesNotContain("Green", SecureAppDataStorage.DecryptString(content));

            void Save(IEnumerable<DownloadPackage> values)
            {
                if (history) storage.SaveHistory(values, sync: true);
                else storage.SaveDownloads(values, sync: true);
            }

            List<DownloadPackage> Load(DownloadPersistenceService service) =>
                history ? service.LoadHistory() : service.LoadDownloads();
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void MarkerChangesAloneTriggerSaveAndUnknownColorsLeavePackagesReadable()
    {
        var root = Directory.CreateTempSubdirectory("PackageColor_");
        try
        {
            string path = Path.Combine(root.FullName, "downloads.json");
            File.WriteAllText(path, """[{"Name":"Legacy"},{"Name":"Future","MarkerColor":"Ultraviolet"}]""");
            using var storage = new DownloadPersistenceService(path);
            var packages = new ObservableCollection<DownloadPackage>(storage.LoadDownloads());
            Assert.Equal(new[] { "Legacy", "Future" }, packages.Select(p => p.Name));
            Assert.All(packages, p => Assert.Equal(PackageColor.None, p.MarkerColor));
            storage.TrackPackages(packages);
            packages[0].MarkerColor = PackageColor.None;
            Assert.False(storage.IsDirty);
            packages[0].MarkerColor = PackageColor.Blue;
            Assert.True(SpinWait.SpinUntil(() => File.Exists(path + ".bak") &&
                SecureAppDataStorage.IsEncrypted(DownloadPersistenceService.ReadFileWithRetry(path)), TimeSpan.FromSeconds(5)));
            using var reopened = new DownloadPersistenceService(path);
            Assert.Equal(new[] { PackageColor.Blue, PackageColor.None }, reopened.LoadDownloads().Select(p => p.MarkerColor));
        }
        finally { root.Delete(true); }
    }
}
