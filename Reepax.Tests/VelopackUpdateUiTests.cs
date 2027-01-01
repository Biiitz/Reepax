using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using Reepax.Services;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.Update;
using Reepax.Views;

namespace Reepax.Tests;

public partial class DialogUiTests
{
    [Theory]
    [InlineData("https://example.test/notes#section", true)]
    [InlineData("http://example.test/path", true)]
    [InlineData("file:///C:/test.txt", false)]
    [InlineData("custom:command", false)]
    [InlineData("https://user@example.test/", false)]
    [InlineData("//example.test", false)]
    public void UpdateDialog_OpensOnlyWebLinks(string address, bool allowed) =>
        Assert.Equal(allowed, UpdateDialog.IsWebLink(address));

    [Fact]
    public async Task UpdateDialog_LoadsPublishedNotesInAnIsolatedViewerWithoutOverlappingActions()
    {
        RunInSta(EnsureSettingsTheme);
        await _staDispatcher!.InvokeAsync(async () =>
        {
            var profile = Directory.CreateTempSubdirectory("NotesPreview_");
            string? previous = SettingsService.AppDataDirectoryOverride;
            var shutdown = Application.Current.ShutdownMode;
            var settings = SettingsService.Instance.Settings;
            var bounds = (settings.UpdateDialogWidth, settings.UpdateDialogHeight,
                settings.UpdateDialogLeft, settings.UpdateDialogTop, settings.IsUpdateDialogMaximized);
            UpdateDialog? dialog = null;
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                SettingsService.AppDataDirectoryOverride = profile.FullName;
                Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                dialog = new UpdateDialog(new UpdateInfo
                {
                    CurrentVersion = "26.11.3", NewVersion = "26.12.1", Changelog = "Text fallback",
                    ChangelogHtml = "<p><strong>Ready</strong> 🎉</p><table><tr><td>12</td></tr></table>",
                    SetupAssetUrl = "https://example.test/setup.exe", SetupAssetSize = 1,
                    Sha256ChecksumAssetUrl = "https://example.test/SHA256SUMS.txt"
                })
                {
                    WindowState = WindowState.Normal, Left = -16000, Top = -16000, Width = 360, Height = 480,
                    ShowActivated = false
                };
                dialog.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var viewer = Assert.Single(((Grid)dialog.FindName("NotesHost")).Children.OfType<WebView2>());
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                viewer.IsVisibleChanged += (_, _) => { if (viewer.IsVisible) ready.TrySetResult(); };
                if (!viewer.IsVisible) await ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
                var core = viewer.CoreWebView2;
                core.Environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
                Assert.False(core.Settings.IsScriptEnabled);
                Assert.False(core.Settings.IsWebMessageEnabled);
                Assert.False(core.Settings.AreHostObjectsAllowed);
                Assert.True(core.Profile.IsInPrivateModeEnabled);
                Assert.Equal(Visibility.Collapsed, ((FlowDocumentScrollViewer)dialog.FindName("ChangelogViewer")).Visibility);
                var left = (Button)dialog.FindName("ViewOnGitHubButton");
                var right = (Button)dialog.FindName("LaterButton");
                foreach (double width in new[] { 360d, 860d })
                {
                    dialog.Width = width;
                    dialog.UpdateLayout();
                    Assert.True(viewer.ActualHeight > 0);
                    Assert.True(left.TranslatePoint(new Point(left.ActualWidth, 0), dialog).X < right.TranslatePoint(new Point(), dialog).X);
                }
            }
            finally
            {
                dialog?.Close();
                SettingsService.AppDataDirectoryOverride = previous;
                (settings.UpdateDialogWidth, settings.UpdateDialogHeight, settings.UpdateDialogLeft,
                    settings.UpdateDialogTop, settings.IsUpdateDialogMaximized) = bounds;
                Application.Current.ShutdownMode = shutdown;
            }
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            profile.Delete(true);
        }).Task.Unwrap();
    }

    [Theory]
    [InlineData("en", ThemeCatalog.DefaultId, "Preparing update: 50%", true, false)]
    [InlineData("de", ThemeCatalog.MacOSId, "Update wird vorbereitet: 50%", true, false)]
    [InlineData("en", ThemeCatalog.DefaultId, "Preparing update: 50%", false, false)]
    [InlineData("en", ThemeCatalog.DefaultId, "Preparing update: 50%", false, true)]
    [InlineData("de", ThemeCatalog.MacOSId, "Update wird vorbereitet: 50%", false, true)]
    public void UpdateDialog_OffersInstallOrMigrationInstructions(string language, string theme, string progress,
        bool packageUpdate, bool migrationRequired)
    {
        RunInSta(() =>
        {
            EnsureSettingsTheme();
            string previousLanguage = LocalizationService.Instance.CurrentLanguage;
            string previousTheme = ThemeService.Instance.CurrentTheme.Id;
            var previousShutdown = Application.Current.ShutdownMode;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var settings = SettingsService.Instance.Settings;
            var previousBounds = (settings.UpdateDialogWidth, settings.UpdateDialogHeight,
                settings.UpdateDialogLeft, settings.UpdateDialogTop, settings.IsUpdateDialogMaximized);
            UpdateDialog? dialog = null;
            try
            {
                LocalizationService.Instance.CurrentLanguage = language;
                ThemeService.Instance.SelectTheme(theme, save: false);
                var release = new Velopack.VelopackAsset { Version = Velopack.SemanticVersion.Parse("26.11.2") };
                dialog = new UpdateDialog(new UpdateInfo
                {
                    NewVersion = "26.11.2", Changelog = "Example release notes", SetupAssetSize = 1,
                    SetupAssetUrl = packageUpdate ? "https://example.test/package.nupkg" : "https://example.test/setup.exe",
                    Sha256ChecksumAssetUrl = packageUpdate ? null : "https://example.test/SHA256SUMS.txt",
                    PackageUpdate = packageUpdate ? new Velopack.UpdateInfo(release, false) : null,
                    RequiresPerUserMigration = migrationRequired
                });
                Assert.Equal(migrationRequired ? Visibility.Collapsed : Visibility.Visible,
                    ((Button)dialog.FindName("InstallUpdateButton")).Visibility);
                Assert.Equal(Visibility.Collapsed, ((Button)dialog.FindName("GetUpdateButton")).Visibility);
                Assert.Equal(progress, Loc.Format("UpdateDialog_Status_PackageProgress", 50));
                if (migrationRequired)
                {
                    var instructions = (TextBlock)dialog.FindName("UpdateStatusTextBlock");
                    Assert.Equal(TextWrapping.Wrap, instructions.TextWrapping);
                    Assert.Equal(Loc.Get("UpdateDialog_Status_MigrationRequired"), instructions.Text);
                    Assert.Contains(language == "de" ? "Adminrechte" : "administrator rights", instructions.Text);
                    Assert.Equal(Visibility.Visible, ((Button)dialog.FindName("ViewOnGitHubButton")).Visibility);
                    Assert.Equal(Visibility.Visible, ((Grid)dialog.FindName("UpdateProgressPanel")).Visibility);
                    Assert.Equal(Visibility.Collapsed, ((ProgressBar)dialog.FindName("UpdateProgressBar")).Visibility);
                }
            }
            finally
            {
                dialog?.Close();
                (settings.UpdateDialogWidth, settings.UpdateDialogHeight, settings.UpdateDialogLeft,
                    settings.UpdateDialogTop, settings.IsUpdateDialogMaximized) = previousBounds;
                LocalizationService.Instance.CurrentLanguage = previousLanguage;
                ThemeService.Instance.SelectTheme(previousTheme, save: false);
                Application.Current.ShutdownMode = previousShutdown;
            }
        });
    }
}
