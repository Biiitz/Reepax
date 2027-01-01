using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Reepax.Converters;
using Reepax.Services;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.Update;

namespace Reepax.Views;

public partial class UpdateDialog : Window
{
    private readonly UpdateInfo _updateInfo;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;
    private bool _isApplying;

    public UpdateDialog(UpdateInfo updateInfo)
    {
        InitializeComponent();
        _updateInfo = updateInfo ?? throw new ArgumentNullException(nameof(updateInfo));

        CurrentVersionTextBlock.Text = !string.IsNullOrWhiteSpace(updateInfo.CurrentVersion)
            ? updateInfo.CurrentVersion
            : AppUpdateService.AppCurrentVersion;

        NewVersionTextBlock.Text = !string.IsNullOrWhiteSpace(updateInfo.NewVersion)
            ? updateInfo.NewVersion
            : "Update";

        ReleaseDateTextBlock.Text = !string.IsNullOrWhiteSpace(updateInfo.FormattedDate)
            ? updateInfo.FormattedDate
            : DateTime.Now.ToString("dd.MM.yyyy");

        ChangelogViewer.Document = MarkdownDocumentRenderer.CreateFlowDocument(updateInfo.Changelog);

        if (_updateInfo.RequiresPerUserMigration)
        {
            ShowMigrationInstructions();
        }
        else if (_updateInfo.HasDirectAsset && _updateInfo.TargetDownloadSize > 0 &&
            (_updateInfo.IsPackageUpdate || _updateInfo.Sha256ChecksumAssetUrl != null))
        {
            InstallUpdateButton.Visibility = Visibility.Visible;
            ViewOnGitHubButton.Visibility = Visibility.Visible;
            GetUpdateButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            ViewOnGitHubButton.Visibility = Visibility.Collapsed;
            GetUpdateButton.Visibility = Visibility.Visible;
            UpdateProgressPanel.Visibility = Visibility.Visible;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateStatusTextBlock.Text = Loc.Get("Toolbar_UpdateIncomplete_ToolTip");
        }

        RestoreWindowBounds();

        LocationChanged += (_, _) => SaveWindowBounds();
        SizeChanged += (_, _) =>
        {
            bool compact = ActualWidth < 450;
            ReleaseLinkLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            ReleaseLinkIcon.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 6, 0);
            CurrentVersionLabel.Orientation = NewVersionLabel.Orientation =
                compact ? Orientation.Vertical : Orientation.Horizontal;
            SaveWindowBounds();
            UpdateChangelogLineIndicator(null);
        };
        StateChanged += (_, _) =>
        {
            SaveWindowBounds();
            UpdateChangelogLineIndicator(null);
        };
        Loaded += UpdateDialog_Loaded;

        ThemeService.Instance.ThemeChanged += UpdateTitleBarTheme;
        ThemeService.ApplyDarkTitleBar(this, ThemeService.Instance.IsDarkMode);
    }

    private void UpdateTitleBarTheme(bool isDark)
    {
        ThemeService.ApplyDarkTitleBar(this, isDark);
        if (_notes != null && _updateInfo.ChangelogHtml is { } html)
        {
            DisposeNotes();
            _ = ShowPublishedNotesAsync(html);
        }
    }

    private void RestoreWindowBounds()
    {
        try
        {
            var settings = SettingsService.Instance.Settings;
            if (settings.UpdateDialogWidth <= 450 || settings.UpdateDialogHeight > 520)
            {
                // Reset legacy tall/narrow format to new wide/shorter default
                Width = 600;
                Height = 450;
            }
            else
            {
                if (settings.UpdateDialogWidth > 300) Width = settings.UpdateDialogWidth;
                if (settings.UpdateDialogHeight > 200) Height = settings.UpdateDialogHeight;
            }

            if (settings.UpdateDialogLeft.HasValue && settings.UpdateDialogTop.HasValue)
            {
                var virtualLeft = SystemParameters.VirtualScreenLeft;
                var virtualTop = SystemParameters.VirtualScreenTop;
                var virtualWidth = SystemParameters.VirtualScreenWidth;
                var virtualHeight = SystemParameters.VirtualScreenHeight;

                if (settings.UpdateDialogLeft.Value >= virtualLeft - 50 &&
                    settings.UpdateDialogLeft.Value < virtualLeft + virtualWidth - 50 &&
                    settings.UpdateDialogTop.Value >= virtualTop - 50 &&
                    settings.UpdateDialogTop.Value < virtualTop + virtualHeight - 50)
                {
                    Left = settings.UpdateDialogLeft.Value;
                    Top = settings.UpdateDialogTop.Value;
                }
                else
                {
                    CenterOnOwnerOrScreen();
                }
            }
            else
            {
                CenterOnOwnerOrScreen();
            }

            if (settings.IsUpdateDialogMaximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        catch { }
    }

    private void CenterOnOwnerOrScreen()
    {
        var owner = Owner ?? Application.Current?.MainWindow;
        if (owner != null && owner.IsVisible && owner.WindowState != WindowState.Minimized)
        {
            Left = Math.Max(0, owner.Left + (owner.Width - Width) / 2);
            Top = Math.Max(0, owner.Top + (owner.Height - Height) / 2);
        }
        else
        {
            Left = Math.Max(0, (SystemParameters.PrimaryScreenWidth - Width) / 2);
            Top = Math.Max(0, (SystemParameters.PrimaryScreenHeight - Height) / 2);
        }
    }

    private void SaveWindowBounds()
    {
        if (!IsLoaded) return;
        try
        {
            var settings = SettingsService.Instance.Settings;
            if (WindowState == WindowState.Normal)
            {
                double currentWidth = !double.IsNaN(Width) && Width > 200 ? Width : ActualWidth;
                double currentHeight = !double.IsNaN(Height) && Height > 150 ? Height : ActualHeight;

                if (currentWidth > 200) settings.UpdateDialogWidth = currentWidth;
                if (currentHeight > 150) settings.UpdateDialogHeight = currentHeight;
                settings.UpdateDialogLeft = Left;
                settings.UpdateDialogTop = Top;
                settings.IsUpdateDialogMaximized = false;
            }
            else if (WindowState == WindowState.Maximized)
            {
                settings.IsUpdateDialogMaximized = true;
                if (RestoreBounds.Width > 200 && RestoreBounds.Height > 150)
                {
                    settings.UpdateDialogWidth = RestoreBounds.Width;
                    settings.UpdateDialogHeight = RestoreBounds.Height;
                    settings.UpdateDialogLeft = RestoreBounds.Left;
                    settings.UpdateDialogTop = RestoreBounds.Top;
                }
            }

            SettingsService.Instance.SaveSettings();
        }
        catch { }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_isApplying) { e.Cancel = true; return; }
        if (_isDownloading && _downloadCts != null)
        {
            try { _downloadCts.Cancel(); } catch { }
        }
        base.OnClosing(e);
        SaveWindowBounds();
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInfo.RequiresPerUserMigration) return;
        if (_isDownloading || !await AppUpdateService.OperationGate.WaitAsync(0)) return;
        _isDownloading = true;
        string? workspace = null;
        bool showDownloadProgress = true;

        _downloadCts = new CancellationTokenSource();
        InstallUpdateButton.IsEnabled = false;
        ViewOnGitHubButton.IsEnabled = false;
        LaterButton.Content = Loc.Get("UpdateDialog_Button_Cancel");

        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressBar.Value = 0;
        UpdateProgressBar.IsIndeterminate = false;
        UpdateStatusTextBlock.Text = Loc.Get("UpdateDialog_Status_Starting");

        try
        {
            var progress = new Progress<(long bytesDownloaded, long totalBytes)>(p =>
            {
                if (!showDownloadProgress) return;
                if (p.totalBytes > 0)
                {
                    UpdateProgressBar.IsIndeterminate = false;
                    double pct = Math.Clamp((double)p.bytesDownloaded / p.totalBytes * 100.0, 0, 100);
                    UpdateProgressBar.Value = pct;
                    UpdateStatusTextBlock.Text = _updateInfo.IsPackageUpdate
                        ? Loc.Format("UpdateDialog_Status_PackageProgress", (int)pct)
                        : Loc.Format(
                        "UpdateDialog_Status_Progress",
                        BytesToHumanReadableConverter.FormatBytes(p.bytesDownloaded),
                        BytesToHumanReadableConverter.FormatBytes(p.totalBytes),
                        (int)pct);
                }
                else
                {
                    UpdateProgressBar.IsIndeterminate = true;
                    UpdateStatusTextBlock.Text = BytesToHumanReadableConverter.FormatBytes(p.bytesDownloaded);
                }
            });

            var downloadedFile = await AppUpdateService.Instance.DownloadUpdateAsync(_updateInfo, progress, _downloadCts.Token);

            showDownloadProgress = false;
            workspace = System.IO.Path.GetDirectoryName(downloadedFile);

            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = 100;
            UpdateStatusTextBlock.Text = Loc.Format("UpdateDialog_Status_ReadyRestarting", _updateInfo.NewVersion);

            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);

            if (Application.Current?.MainWindow?.DataContext is Reepax.ViewModels.MainViewModel viewModel)
                await viewModel.WaitForRemovalAsync().WaitAsync(_downloadCts.Token);
            _downloadCts.Token.ThrowIfCancellationRequested();
            _isApplying = true;
            LaterButton.IsEnabled = false;
            bool applied = await AppUpdateService.Instance.ApplyDownloadedUpdateAsync(_updateInfo, downloadedFile);
            if (!applied) throw new InvalidOperationException(AppUpdateService.Instance.LastApplyError ?? Loc.Get("UpdateDialog_Status_StartFailed"));
        }
        catch (OperationCanceledException)
        {
            UpdateStatusTextBlock.Text = Loc.Get("UpdateDialog_Status_Cancelled");
            ResetUiAfterDownload();
        }
        catch (Exception ex)
        {
            ResetUiAfterDownload();
            if (_updateInfo.RequiresPerUserMigration)
            {
                ShowMigrationInstructions();
            }
            else
            {
                AppLogger.Error("[UpdateDialog] Update download failed", ex);
                UpdateStatusTextBlock.Text = Loc.Format("UpdateDialog_Status_Failed", ex.Message);
                ViewOnGitHubButton.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            showDownloadProgress = false;
            _isApplying = false;
            LaterButton.IsEnabled = true;
            if (!_updateInfo.IsPackageUpdate && workspace != null && !_isDownloading) AppUpdateService.DeleteUpdateWorkspace(workspace);
            AppUpdateService.OperationGate.Release();
        }
    }

    private void ShowMigrationInstructions()
    {
        MinHeight = 440;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        GetUpdateButton.Visibility = Visibility.Collapsed;
        ViewOnGitHubButton.Visibility = Visibility.Visible;
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateStatusTextBlock.TextWrapping = TextWrapping.Wrap;
        UpdateStatusTextBlock.Text = Loc.Get("UpdateDialog_Status_MigrationRequired");
    }

    private void ResetUiAfterDownload()
    {
        _isDownloading = false;
        InstallUpdateButton.IsEnabled = true;
        ViewOnGitHubButton.IsEnabled = true;
        LaterButton.Content = Loc.Get("UpdateDialog_Button_Later");
        _downloadCts?.Dispose();
        _downloadCts = null;
    }

    private void ViewOnGitHubButton_Click(object sender, RoutedEventArgs e)
    {
        OpenReleaseUrlInBrowser();
    }

    private void GetUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        OpenReleaseUrlInBrowser();
        DialogResult = true;
        Close();
    }

    private void OpenReleaseUrlInBrowser()
    {
        OpenNotesLink(string.IsNullOrWhiteSpace(_updateInfo.ReleaseUrl)
            ? "https://github.com/Biiitz/Reepax/releases" : _updateInfo.ReleaseUrl);
    }

    private void LaterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isApplying) return;
        if (_isDownloading && _downloadCts != null)
        {
            _downloadCts.Cancel();
            return;
        }

        DialogResult = false;
        Close();
    }

    private void UpdateDialog_Loaded(object sender, RoutedEventArgs e)
    {
        ChangelogViewer.ApplyTemplate();
        var scv = ChangelogViewer.Template?.FindName("PART_ContentHost", ChangelogViewer) as ScrollViewer
               ?? FindVisualChild<ScrollViewer>(ChangelogViewer);

        if (scv != null)
        {
            scv.ScrollChanged += (_, _) => UpdateChangelogLineIndicator(scv);
        }
        Dispatcher.BeginInvoke(new Action(() => UpdateChangelogLineIndicator(scv)), System.Windows.Threading.DispatcherPriority.Loaded);
        if (!string.IsNullOrWhiteSpace(_updateInfo.ChangelogHtml))
            _ = ShowPublishedNotesAsync(_updateInfo.ChangelogHtml);
    }

    private void ChangelogViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scv = ChangelogViewer.Template?.FindName("PART_ContentHost", ChangelogViewer) as ScrollViewer
               ?? FindVisualChild<ScrollViewer>(ChangelogViewer);

        if (scv != null)
        {
            scv.ScrollToVerticalOffset(scv.VerticalOffset - (e.Delta * 0.5));
            e.Handled = true;
            UpdateChangelogLineIndicator(scv);
        }
    }

    private void ReleaseNotesLineIndicator_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            var scv = ChangelogViewer.Template?.FindName("PART_ContentHost", ChangelogViewer) as ScrollViewer
                   ?? FindVisualChild<ScrollViewer>(ChangelogViewer);
            if (scv != null)
            {
                scv.ScrollToVerticalOffset(scv.VerticalOffset + Math.Max(40, scv.ViewportHeight * 0.7));
                e.Handled = true;
                UpdateChangelogLineIndicator(scv);
            }
        }
    }

    private void UpdateChangelogLineIndicator(ScrollViewer? scv)
    {
        if (ChangelogViewer.Visibility != Visibility.Visible) return;
        if (scv == null)
        {
            ChangelogViewer.ApplyTemplate();
            scv = ChangelogViewer.Template?.FindName("PART_ContentHost", ChangelogViewer) as ScrollViewer
               ?? FindVisualChild<ScrollViewer>(ChangelogViewer);
        }
        if (scv == null) return;

        var changelog = _updateInfo?.Changelog;
        if (string.IsNullOrWhiteSpace(changelog))
        {
            ReleaseNotesLineIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        var lines = changelog.TrimEnd().Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        int totalLines = lines.Length;
        if (totalLines <= 1 || scv.ExtentHeight <= scv.ViewportHeight)
        {
            ReleaseNotesLineIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        double remainingPixels = scv.ExtentHeight - (scv.VerticalOffset + scv.ViewportHeight);
        if (remainingPixels <= 1.5)
        {
            ReleaseNotesLineIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        double avgLineHeight = scv.ExtentHeight / totalLines;
        int remainingLines = (int)Math.Max(1, Math.Round(remainingPixels / avgLineHeight));
        remainingLines = Math.Min(remainingLines, totalLines - 1);

        ReleaseNotesLineIndicatorText.Text = Loc.Format("LineIndicator_Remaining", remainingLines, totalLines);
        ReleaseNotesLineIndicator.Visibility = Visibility.Visible;
    }

    private static T? FindVisualChild<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent == null) return null;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typedChild) return typedChild;
            var desc = FindVisualChild<T>(child);
            if (desc != null) return desc;
        }
        return null;
    }

    protected override void OnClosed(EventArgs e)
    {
        ThemeService.Instance.ThemeChanged -= UpdateTitleBarTheme;
        DisposeNotes();
        base.OnClosed(e);
    }
}
