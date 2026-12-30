using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.AdBlock;
using Reepax.Services.Browser;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;

namespace Reepax.Views;

/// <summary>
/// External browser window for filehoster links that require manual interaction
/// (captcha / download button click) (Scenario C).
/// The actual download stream is intercepted and transferred into the app engine.
/// </summary>
public partial class BrowserWindow : Window
{
    private readonly int _windowId;
    private readonly DownloadItem _item;
    private BrowserWindowController? _controller;
    private BrowserExtensionService? _extensionService;
    private readonly System.Windows.Threading.DispatcherTimer? _revealTimer;

    public int WindowId => _windowId;
    public DownloadItem Item => _item;

    public BrowserWindow(int windowId, DownloadItem item, bool startHidden = false)
    {
        InitializeComponent();
        ThemeService.ApplyDarkTitleBar(this, ThemeService.Instance.IsDarkMode);
        ThemeService.Instance.ThemeChanged += UpdateTitleBarTheme;

        _windowId = windowId;
        _item = item;

        Title = $"Reepax Browser {windowId} – {item.HosterName}";
        HosterText.Text = item.HosterName;
        UrlText.Text = item.OriginalUrl;

        // ONLY direct download links and auto-resolvers start minimized.
        // All other links (hoster landing pages, captchas, countdowns, etc.) open in normal window state.
        bool isDirect = startHidden ||
                        FastHostResolver.IsDirectDownloadUrl(item.OriginalUrl) ||
                        !string.IsNullOrWhiteSpace(item.DirectDownloadUrl);

        WindowState = isDirect ? WindowState.Minimized : WindowState.Normal;
        ShowInTaskbar = !isDirect;
        EnsureRestoreBoundsCentered();

        if (isDirect)
        {
            Opacity = 0;
            // Auto-resolver / direct link: window starts minimized.
            // If automatic resolution fails (e.g. interactive captcha challenge),
            // the window is brought to the foreground after 60s so the user can interact.
            Title = $"Reepax Auto-Resolver – {item.HosterName}";

            _revealTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(60)
            };
            _revealTimer.Tick += (_, _) => Reveal();
            _revealTimer.Start();
        }

        Loaded += BrowserWindow_Loaded;
        StateChanged += BrowserWindow_StateChanged;
    }

    /// <summary>Reveals a minimized auto-resolver window in normal state for manual user interaction.</summary>
    public void Reveal()
    {
        _revealTimer?.Stop();
        Opacity = 1;
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Show();
        Activate();
    }

    internal void HideForResponseTransfer()
    {
        _revealTimer?.Stop();
        Hide();
    }

    private void BrowserWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
        {
            try
            {
                WebView?.InvalidateVisual();
                WebView?.UpdateLayout();
            }
            catch { }
        }
    }

    private void EnsureRestoreBoundsCentered()
    {
        try
        {
            var screenWidth = SystemParameters.PrimaryScreenWidth;
            var screenHeight = SystemParameters.PrimaryScreenHeight;
            var width = Width > 0 ? Width : 1100;
            var height = Height > 0 ? Height : 760;
            Left = Math.Max(0, (screenWidth - width) / 2);
            Top = Math.Max(0, (screenHeight - height) / 2);
        }
        catch { }
    }

    private async void BrowserWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= BrowserWindow_Loaded;

        try
        {
            var controller = new BrowserWindowController(_windowId, WebView);
            _controller = controller;
            controller.ResponseTransferStarted += HideForResponseTransfer;
            controller.BlockedCountChanged += UpdateShield;
            await controller.InitializeAsync();

            // Window may have been closed during asynchronous initialization
            if (_controller == null)
                return;

            _extensionService = BrowserExtensionService.Instance;
            _extensionService.ExtensionsChanged += RefreshExtensions;
            RefreshExtensions();

            if (controller.IsInitialized)
            {
                controller.Navigate(_item.OriginalUrl);
            }
            else
            {
                QueueManager.Instance.OnWindowNavigationFailed(_windowId, Services.Localization.Loc.Get("Browser_WebViewInitFailed"));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[BrowserWindow {_windowId}] Initialisierungsfehler", ex);
            QueueManager.Instance.OnWindowNavigationFailed(_windowId, ex.Message);
        }
    }


    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (WebView?.CoreWebView2 != null)
            {
                WebView.CoreWebView2.Reload();
                return;
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(_item.OriginalUrl))
        {
            _controller?.Navigate(_item.OriginalUrl);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    // ==================== Erweiterungen (Extensions-Toolbar) ====================

    private void RefreshExtensions()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(RefreshExtensions);
            return;
        }
        if (_extensionService == null) return;
        foreach (var page in OwnedWindows.OfType<ExtensionOptionsWindow>().ToArray())
            if (_extensionService.FindCurrentExtension(page.Extension)?.IsEnabled != true)
                page.Close();
        foreach (Button button in ExtensionsPanel.Children)
            button.ContextMenu.IsOpen = false;
        ExtensionsPanel.Children.Clear();

        foreach (var ext in _extensionService.Extensions)
        {
            var button = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ToolTip = BuildExtensionTooltip(ext),
                Tag = ext
            };

            if (!string.IsNullOrWhiteSpace(ext.IconPath) && File.Exists(ext.IconPath))
            {
                try
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.UriSource = new Uri(ext.IconPath, UriKind.Absolute);
                    bitmap.DecodePixelWidth = 32;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    button.Content = new Image { Source = bitmap, Width = 16, Height = 16 };
                }
                catch
                {
                    button.Content = CreateFallbackExtensionIcon();
                }
            }
            else
            {
                button.Content = CreateFallbackExtensionIcon();
            }

            if (!ext.IsEnabled)
            {
                button.Opacity = 0.35;
            }

            button.Click += ExtensionIcon_Click;
            button.ContextMenu = BuildExtensionContextMenu(button, ext);
            ExtensionsPanel.Children.Add(button);
        }
    }

    private System.Windows.Shapes.Path CreateFallbackExtensionIcon()
    {
        return new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("IconSettings"),
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform
        };
    }

    private static string BuildExtensionTooltip(BrowserExtensionInfo ext)
    {
        var tooltip = ext.IsEnabled ? ext.Name : $"{ext.Name} {Services.Localization.Loc.Get("Browser_ExtensionDisabled")}";
        if (!string.IsNullOrWhiteSpace(ext.InstallError))
        {
            tooltip += $"\n{Services.Localization.Loc.Format("Browser_ExtensionInstallError", ext.InstallError)}";
        }
        else if (ext.IsEnabled && !ext.HasPage)
        {
            tooltip += $"\n{Services.Localization.Loc.Get("Browser_ExtensionNoOptionsPage")}";
        }
        else if (ext.IsEnabled)
        {
            tooltip += $"\n{Services.Localization.Loc.Get("Browser_ExtensionTooltipHint")}";
        }
        return tooltip;
    }

    private bool IsCurrent(Button button, BrowserExtensionInfo ext) =>
        button.Parent == ExtensionsPanel && _extensionService?.Extensions.Contains(ext) == true;

    private void OpenExtensionPage(Button button, BrowserExtensionInfo ext, string url)
    {
        if (!IsCurrent(button, ext) || !ext.IsEnabled || string.IsNullOrWhiteSpace(url)) return;
        new ExtensionOptionsWindow(ext, url) { Owner = this }.Show();
    }

    private ContextMenu BuildExtensionContextMenu(Button button, BrowserExtensionInfo ext)
    {
        var menu = new ContextMenu();

        if (ext.IsEnabled && !string.IsNullOrWhiteSpace(ext.PopupPageUrl))
        {
            var openPopupItem = new MenuItem { Header = ext.Name };
            openPopupItem.Click += (_, _) => OpenExtensionPage(button, ext, ext.PopupPageUrl);
            menu.Items.Add(openPopupItem);
        }

        if (ext.IsEnabled && !string.IsNullOrWhiteSpace(ext.OptionsPageUrl) &&
            !string.Equals(ext.OptionsPageUrl, ext.PopupPageUrl, StringComparison.OrdinalIgnoreCase))
        {
            var openOptionsItem = new MenuItem { Header = Services.Localization.Loc.Get("Browser_ExtensionOptions") };
            openOptionsItem.Click += (_, _) => OpenExtensionPage(button, ext, ext.OptionsPageUrl);
            menu.Items.Add(openOptionsItem);
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        bool enabled = !ext.IsEnabled;
        var toggleItem = new MenuItem
        {
            Header = ext.IsEnabled ? Services.Localization.Loc.Get("Browser_ExtensionDisable") : Services.Localization.Loc.Get("Browser_ExtensionEnable")
        };
        toggleItem.Click += async (_, _) =>
        {
            if (!IsCurrent(button, ext)) return;
            try
            {
                if (await BrowserExtensionService.Instance.SetEnabledAsync(ext, enabled))
                    Services.Audio.AudioNotificationService.Instance.PlaySwitch(enabled);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[Extensions] Could not change extension activation", ex);
                if (_extensionService == null) return;
                System.Windows.MessageBox.Show(this, Services.Localization.Loc.Get("Browser_ExtensionActionFailed"),
                    Services.Localization.Loc.Get("Common_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
        menu.Items.Add(toggleItem);

        var openFolderItem = new MenuItem { Header = Services.Localization.Loc.Get("Browser_ExtensionOpenFolder") };
        openFolderItem.Click += (_, _) =>
        {
            if (!IsCurrent(button, ext)) return;
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{ext.FolderPath}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                try { Process.Start(new ProcessStartInfo { FileName = ext.FolderPath, UseShellExecute = true }); } catch { }
            }
        };
        menu.Items.Add(openFolderItem);

        menu.Items.Add(new Separator());

        var removeItem = new MenuItem { Header = Services.Localization.Loc.Get("Browser_ExtensionRemove") };
        removeItem.Click += async (_, _) =>
        {
            if (!IsCurrent(button, ext)) return;
            if (ConfirmDialog.Show(Services.Localization.Loc.Get("Dialog_RemoveExtensionTitle"),
                    Services.Localization.Loc.Format("Dialog_RemoveExtensionMessage", ext.Name),
                    Services.Localization.Loc.Get("Common_Yes"),
                    Services.Localization.Loc.Get("Common_No")) && IsCurrent(button, ext))
            {
                try
                {
                    await BrowserExtensionService.Instance.RemoveAsync(ext);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("[Extensions] Could not remove extension", ex);
                    if (_extensionService == null) return;
                    System.Windows.MessageBox.Show(this, Services.Localization.Loc.Get("Browser_ExtensionActionFailed"),
                        Services.Localization.Loc.Get("Common_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        };
        menu.Items.Add(removeItem);

        return menu;
    }

    private void ExtensionIcon_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BrowserExtensionInfo ext } button)
            OpenExtensionPage(button, ext, ext.PopupOrOptionsUrl);
    }

    private void UpdateShield(int count)
    {
        ShieldHostText.Text = _controller?.CurrentPageHost is { Length: > 0 } host ? host : "–";
        ShieldCountLarge.Text = count.ToString();
        ShieldBadgeText.Text = count > 99 ? "99+" : ShieldCountLarge.Text;
        ShieldBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShieldButton_Click(object sender, RoutedEventArgs e)
    {
        ShieldPopup.IsOpen = true;
    }

    private async void UpdateLists_Click(object sender, RoutedEventArgs e)
    {
        UpdateListsButton.IsEnabled = false;
        UpdateListsButton.Content = Services.Localization.Loc.Get("Browser_Shield_UpdatingLists");
        try
        {
            var result = await AdBlockRustEngine.Instance.UpdateFilterListsAsync();
            if (result == FilterUpdateResult.NewFiltersApplied)
            {
                UpdateListsButton.Content = Services.Localization.Loc.Get("Browser_Shield_ListsUpdatedNew");
            }
            else if (result == FilterUpdateResult.AlreadyUpToDate)
            {
                UpdateListsButton.Content = Services.Localization.Loc.Get("Browser_Shield_ListsUpToDate");
            }
            else
            {
                UpdateListsButton.Content = Services.Localization.Loc.Get("Browser_Shield_ListsUpdateFailed");
            }

            await System.Threading.Tasks.Task.Delay(2500);
            UpdateListsButton.Content = Services.Localization.Loc.Get("Browser_Shield_UpdateLists");
        }
        catch
        {
            UpdateListsButton.Content = Services.Localization.Loc.Get("Browser_Shield_ListsUpdateFailed");
            await System.Threading.Tasks.Task.Delay(2500);
            UpdateListsButton.Content = Services.Localization.Loc.Get("Browser_Shield_UpdateLists");
        }
        finally
        {
            UpdateListsButton.IsEnabled = true;
        }
    }

    private void UpdateTitleBarTheme(bool isDark)
    {
        ThemeService.ApplyDarkTitleBar(this, isDark);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_extensionService != null)
        {
            _extensionService.ExtensionsChanged -= RefreshExtensions;
            _extensionService = null;
        }
        base.OnClosed(e);
        _revealTimer?.Stop();
        ThemeService.Instance.ThemeChanged -= UpdateTitleBarTheme;
        StateChanged -= BrowserWindow_StateChanged;
        if (_controller != null)
        {
            _controller.BlockedCountChanged -= UpdateShield;
            _controller.Dispose();
            _controller = null;
        }
        try { WebView?.Dispose(); } catch { }
    }
}
