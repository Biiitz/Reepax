using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.ViewModels;

namespace Reepax.Views;

public partial class AddLinksDialog : Window
{
    public string EnteredText { get; private set; } = string.Empty;
    public string CustomPackageName => _editingPackage != null || _isPackageNameUserEdited
        ? PackageNameTextBox.Text.Trim() : string.Empty;
    public string CustomDownloadDirectory { get; private set; } = string.Empty;
    public bool AutoExtractArchives { get; private set; } = false;
    public bool LowResourceExtraction { get; private set; } = false;
    public bool DeleteArchiveAfterExtraction { get; private set; } = false;
    public bool MoveArchiveToRecycleBin { get; private set; } = false;

    private bool _isPackageNameUserEdited;
    private bool _isUpdatingPackageNameInternally;
    private bool _closed;

    private readonly DownloadPackage? _editingPackage;
    private readonly bool _isAddingLinksToExisting;
    private readonly bool _isLockedDueToCompletedExtraction;

    public bool IsEditMode => _editingPackage != null && !_isAddingLinksToExisting;
    public bool IsAddingLinksToExisting => _isAddingLinksToExisting;
    public DownloadPackage? EditingPackage => _editingPackage;

    private readonly Func<IDataObject?> _readClipboardData;

    public AddLinksDialog(string? initialText = null)
        : this(initialText, null, false)
    {
    }

    public AddLinksDialog(DownloadPackage editingPackage)
        : this(null, editingPackage, false)
    {
    }

    public AddLinksDialog(string? initialText, DownloadPackage? editingPackage, bool isAddingLinksToExisting = false)
        : this(initialText, editingPackage, isAddingLinksToExisting, Clipboard.GetDataObject)
    {
    }

    internal AddLinksDialog(string? initialText, DownloadPackage? editingPackage, bool isAddingLinksToExisting,
        Func<IDataObject?> readClipboardData)
    {
        _readClipboardData = readClipboardData;
        _editingPackage = editingPackage;
        _isAddingLinksToExisting = isAddingLinksToExisting;
        InitializeComponent();
        ThemeService.ApplyDarkTitleBar(this, ThemeService.Instance.IsDarkMode);
        DataObject.AddPastingHandler(LinksTextBox, LinksTextBox_Pasting);

        bool isPackageCompletedOrExtracted = _editingPackage != null &&
            (_editingPackage.CheckIsFullyCompleted() ||
             _editingPackage.Status == DownloadStatus.Completed ||
             _editingPackage.NextTaskSteps.Any(s => s.Key == "Extract" && s.State == NextTaskStepState.Done));
        _isLockedDueToCompletedExtraction = isPackageCompletedOrExtracted;

        if (_editingPackage != null)
        {
            if (_isAddingLinksToExisting)
            {
                Title = Services.Localization.Loc.Format("Dialog_AddLinksToPackageTitle", _editingPackage.Name);
                AddButton.Content = Services.Localization.Loc.Get("Menu_AddLinksToPackage").TrimEnd('.').Trim();

                if (OptionsBorder != null)
                {
                    OptionsBorder.Visibility = Visibility.Collapsed;
                }

                // Lock package name & path to existing package
                PackageNameTextBox.Text = _editingPackage.Name;
                PackageNameTextBox.IsEnabled = false;
                PackageNameTextBox.ToolTip = Services.Localization.Loc.Get("Dialog_PackageNameLocked_ToolTip");

                DownloadPathTextBox.Text = _editingPackage.SaveDirectory;
                DownloadPathTextBox.IsEnabled = false;
                DownloadPathTextBox.ToolTip = Services.Localization.Loc.Get("Dialog_DownloadPathLocked_ToolTip");
                BrowseFolderButton.IsEnabled = false;
                BrowseFolderButton.ToolTip = Services.Localization.Loc.Get("Dialog_DownloadPathLocked_ToolTip");

                LinksTextBox.Text = GetInitialLinksText(initialText);
            }
            else
            {
                Title = Services.Localization.Loc.Format("Dialog_EditPackageTitle", _editingPackage.Name);
                AddButton.Content = Services.Localization.Loc.Get("Dialog_Button_SavePackage");

                // Populate URLs from package items
                var urls = _editingPackage.Items
                    .Select(i => !string.IsNullOrWhiteSpace(i.OriginalUrl) ? i.OriginalUrl : i.DirectDownloadUrl)
                    .Where(u => !string.IsNullOrWhiteSpace(u));
                LinksTextBox.Text = string.Join(Environment.NewLine, urls);

                DownloadPathTextBox.Text = _editingPackage.SaveDirectory;
                PackageNameTextBox.Text = _editingPackage.Name;
            }

            AutoExtractCheckBox.IsChecked = _editingPackage.AutoExtractArchives;
            if (LowResourceContainer != null)
            {
                LowResourceContainer.IsEnabled = _editingPackage.AutoExtractArchives;
                LowResourceCheckBox.IsChecked = _editingPackage.LowResourceExtraction;
            }
            if (DeleteArchivesCheckBox != null)
            {
                DeleteArchivesCheckBox.IsEnabled = _editingPackage.AutoExtractArchives;
                DeleteArchivesCheckBox.IsChecked = _editingPackage.DeleteArchiveAfterExtraction;
            }
            if (RecycleArchivesCheckBox != null)
            {
                RecycleArchivesCheckBox.IsEnabled = _editingPackage.AutoExtractArchives;
                RecycleArchivesCheckBox.IsChecked = _editingPackage.MoveArchiveToRecycleBin;
            }

            if (_isLockedDueToCompletedExtraction)
            {
                var lockedToolTip = Services.Localization.Loc.Get("Dialog_AutoExtractAlreadyDone_ToolTip");
                AutoExtractCheckBox.IsEnabled = false;
                AutoExtractCheckBox.ToolTip = lockedToolTip;
                if (LowResourceContainer != null)
                {
                    LowResourceContainer.IsEnabled = false;
                }
                if (LowResourceCheckBox != null)
                {
                    LowResourceCheckBox.IsEnabled = false;
                    LowResourceCheckBox.ToolTip = lockedToolTip;
                }
                if (DeleteArchivesCheckBox != null)
                {
                    DeleteArchivesCheckBox.IsEnabled = false;
                    DeleteArchivesCheckBox.ToolTip = lockedToolTip;
                }
                if (RecycleArchivesCheckBox != null)
                {
                    RecycleArchivesCheckBox.IsEnabled = false;
                    RecycleArchivesCheckBox.ToolTip = lockedToolTip;
                }
            }
        }
        else
        {
            var initialDir = SettingsService.Instance.Settings.DefaultDownloadDirectory;
            if (string.IsNullOrWhiteSpace(initialDir))
            {
                initialDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            DownloadPathTextBox.Text = initialDir;

            LinksTextBox.Text = GetInitialLinksText(initialText);

            var settings = SettingsService.Instance.Settings;

            if (settings.AutoExtractArchives)
            {
                AutoExtractCheckBox.IsChecked = true;
                if (LowResourceContainer != null)
                {
                    LowResourceContainer.IsEnabled = true;
                    LowResourceCheckBox.IsChecked = settings.LowResourceExtraction == true;
                }
                if (DeleteArchivesCheckBox != null) DeleteArchivesCheckBox.IsEnabled = true;
                if (RecycleArchivesCheckBox != null) RecycleArchivesCheckBox.IsEnabled = true;

                if (settings.DeleteArchiveAfterExtraction)
                {
                    if (DeleteArchivesCheckBox != null) DeleteArchivesCheckBox.IsChecked = true;
                    if (RecycleArchivesCheckBox != null) RecycleArchivesCheckBox.IsChecked = false;
                }
                else if (settings.MoveArchiveToRecycleBin)
                {
                    if (RecycleArchivesCheckBox != null) RecycleArchivesCheckBox.IsChecked = true;
                    if (DeleteArchivesCheckBox != null) DeleteArchivesCheckBox.IsChecked = false;
                }
            }
        }

        UpdateSummary();
        Loaded += (_, _) =>
        {
            LinksTextBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => UpdateLinksLineIndicator()));
            UpdateLinksLineIndicator();
        };
        SizeChanged += (_, _) => UpdateLinksLineIndicator();
    }

    private string GetInitialLinksText(string? initialText)
    {
        if (!string.IsNullOrWhiteSpace(initialText))
            return LinkExtractor.NormalizeInputText(initialText);

        try
        {
            return GetInputText(_readClipboardData(), requireLink: true) ?? string.Empty;
        }
        catch { return string.Empty; }
    }

    internal static string? GetInputText(IDataObject? data, bool requireLink = false)
    {
        if (data == null) return null;

        var urls = LinkExtractor.ExtractUrlsFromDataObject(data, includePlainText: false);
        if (urls.Count > 0)
            return string.Join(Environment.NewLine, urls);

        // Plain text carries package headings and existing URLs that a URL list would lose.
        var text = data.GetData(DataFormats.UnicodeText) as string;
        if (string.IsNullOrWhiteSpace(text))
            text = data.GetData(DataFormats.Text) as string;
        if (string.IsNullOrWhiteSpace(text) ||
            (requireLink && LinkExtractor.ExtractLinks(text, fileHostersOnly: false).Count == 0))
            return null;

        return LinkExtractor.NormalizeInputText(text);
    }

    private void LinksTextBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        try
        {
            var text = GetInputText(e.DataObject);
            if (text != null)
                e.DataObject = new DataObject(DataFormats.UnicodeText, text);
        }
        catch { }
    }

    internal static bool IsDropDataSupported(IDataObject? data)
    {
        if (data == null) return false;
        return data.GetDataPresent(DataFormats.Html) ||
               data.GetDataPresent("UniformResourceLocatorW") ||
               data.GetDataPresent("UniformResourceLocator") ||
               data.GetDataPresent("text/x-moz-url") ||
               data.GetDataPresent(DataFormats.UnicodeText) ||
               data.GetDataPresent(DataFormats.Text) ||
               data.GetDataPresent(DataFormats.FileDrop);
    }

    private void Dialog_PreviewDragEnter(object sender, DragEventArgs e)
    {
        if (IsDropDataSupported(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Dialog_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (IsDropDataSupported(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Dialog_PreviewDrop(object sender, DragEventArgs e)
    {
        if (!IsDropDataSupported(e.Data))
            return;

        e.Handled = true;

        string? input;
        try { input = GetInputText(e.Data, requireLink: true); }
        catch (ExternalException) { input = null; }
        if (input != null)
        {
            AppendText(input);
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            Task.Run(() =>
            {
                var text = MainWindow.ReadDroppedFiles(files);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    Dispatcher.BeginInvoke(new Action(() => AppendText(text)));
                }
            });
        }
    }

    private void AutoExtractCheckBox_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_isLockedDueToCompletedExtraction)
            return;
        bool isExtractActive = AutoExtractCheckBox.IsChecked == true;
        if (LowResourceContainer != null)
        {
            LowResourceContainer.IsEnabled = isExtractActive;
            if (!isExtractActive)
            {
                LowResourceCheckBox.IsChecked = false;
            }
        }

        if (DeleteArchivesCheckBox != null)
        {
            DeleteArchivesCheckBox.IsEnabled = isExtractActive;
            if (!isExtractActive)
            {
                DeleteArchivesCheckBox.IsChecked = false;
            }
        }

        if (RecycleArchivesCheckBox != null)
        {
            RecycleArchivesCheckBox.IsEnabled = isExtractActive;
            if (!isExtractActive)
            {
                RecycleArchivesCheckBox.IsChecked = false;
            }
        }

        if (isExtractActive && _editingPackage == null)
        {
            var settings = SettingsService.Instance.Settings;
            if (LowResourceCheckBox != null)
            {
                LowResourceCheckBox.IsChecked = settings.LowResourceExtraction == true;
            }

            if (DeleteArchivesCheckBox != null && RecycleArchivesCheckBox != null)
            {
                if (settings.DeleteArchiveAfterExtraction)
                {
                    DeleteArchivesCheckBox.IsChecked = true;
                    RecycleArchivesCheckBox.IsChecked = false;
                }
                else if (settings.MoveArchiveToRecycleBin)
                {
                    RecycleArchivesCheckBox.IsChecked = true;
                    DeleteArchivesCheckBox.IsChecked = false;
                }
            }
        }
    }

    private void DeleteArchivesCheckBox_Checked(object sender, RoutedEventArgs e)
    {
        if (DeleteArchivesCheckBox?.IsChecked == true && RecycleArchivesCheckBox != null)
        {
            RecycleArchivesCheckBox.IsChecked = false;
        }
    }

    private void RecycleArchivesCheckBox_Checked(object sender, RoutedEventArgs e)
    {
        if (RecycleArchivesCheckBox?.IsChecked == true && DeleteArchivesCheckBox != null)
        {
            DeleteArchivesCheckBox.IsChecked = false;
        }
    }

    private void LinksTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSummary();
        UpdateLinksLineIndicator();
    }

    private void LinksLineIndicator_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            for (int i = 0; i < 5; i++)
            {
                LinksTextBox.LineDown();
            }
            e.Handled = true;
            UpdateLinksLineIndicator();
        }
    }

    private void LinksTextBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta < 0)
        {
            for (int i = 0; i < 3; i++) LinksTextBox.LineDown();
        }
        else if (e.Delta > 0)
        {
            for (int i = 0; i < 3; i++) LinksTextBox.LineUp();
        }
        e.Handled = true;
        UpdateLinksLineIndicator();
    }

    private void UpdateLinksLineIndicator()
    {
        if (!IsLoaded || LinksTextBox == null || LinksTextBox.ActualHeight <= 0)
            return;

        int totalLines = LinksTextBox.LineCount;
        if (totalLines <= 1 || string.IsNullOrWhiteSpace(LinksTextBox.Text))
        {
            LinksLineIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        int lastVisible = LinksTextBox.GetLastVisibleLineIndex();
        if (lastVisible < 0)
        {
            Dispatcher.BeginInvoke(new Action(UpdateLinksLineIndicator), System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }

        int remainingLines = totalLines - (lastVisible + 1);
        if (remainingLines <= 0)
        {
            LinksLineIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        LinksLineIndicatorText.Text = Services.Localization.Loc.Format("LineIndicator_Remaining", remainingLines, totalLines);
        LinksLineIndicator.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Appends additional text (e.g. from repeated drag & drop while dialog is open)
    /// to the link textbox.
    /// </summary>
    public void AppendText(string text, bool skipExistingLinks = false)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        string normalized;
        if (skipExistingLinks)
        {
            var extracted = LinkExtractor.ExtractLinks(text, fileHostersOnly: true);
            if (extracted.Count == 0)
                extracted = LinkExtractor.ExtractLinks(text, fileHostersOnly: false);

            var existing = new HashSet<string>(LinkExtractor.ExtractLinks(LinksTextBox.Text, fileHostersOnly: false)
                .Select(link => link.Url), DownloadUrlComparer.Instance);
            extracted.RemoveAll(link => !existing.Add(link.Url));
            if (extracted.Count == 0) return;
            normalized = string.Join(Environment.NewLine, extracted.Select(l => l.Url));
        }
        else
        {
            normalized = LinkExtractor.NormalizeInputText(text);
        }

        if (string.IsNullOrWhiteSpace(normalized))
            return;

        if (string.IsNullOrWhiteSpace(LinksTextBox.Text))
        {
            LinksTextBox.Text = normalized;
        }
        else
        {
            LinksTextBox.Text = LinksTextBox.Text.TrimEnd() + Environment.NewLine + normalized;
        }
    }

    private void PackageNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isUpdatingPackageNameInternally)
        {
            _isPackageNameUserEdited = !string.IsNullOrWhiteSpace(PackageNameTextBox.Text);
        }

        if (PackageNameWatermark != null)
        {
            PackageNameWatermark.Visibility = string.IsNullOrEmpty(PackageNameTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void DownloadPathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSummary();
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isAddingLinksToExisting)
            return;

        var current = DownloadPathTextBox.Text;
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Services.Localization.Loc.Get("Dialog_SelectTargetDirTitle"),
            InitialDirectory = Directory.Exists(current) ? current : SettingsService.Instance.Settings.DefaultDownloadDirectory
        };
        if (dlg.ShowDialog(this) == true)
        {
            DownloadPathTextBox.Text = dlg.FolderName;
            UpdateSummary();
        }
    }

    private void UpdateSummary()
    {
        if (LinksWatermark != null)
        {
            LinksWatermark.Visibility = string.IsNullOrEmpty(LinksTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        }
        if (PackageNameWatermark != null)
        {
            PackageNameWatermark.Visibility = string.IsNullOrEmpty(PackageNameTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        }

        var text = LinksTextBox.Text;
        var links = IsEditMode
            ? LinkExtractor.ExtractPackageEditLinks(text, _editingPackage!.ItemsSnapshot)
            : LinkExtractor.ExtractLinks(text, fileHostersOnly: true);
        if (!IsEditMode && links.Count == 0)
            links = LinkExtractor.ExtractLinks(text, fileHostersOnly: false);
        ExtractionSummaryText.Text = Services.Localization.Loc.Format("AddLinks_LinksDetectedSummary", links.Count);

        if (!_isPackageNameUserEdited && _editingPackage == null)
        {
            var suggestedName = links.Count > 0 ? PackageGrouper.DetermineBestPackageName(links) : string.Empty;
            if (!string.Equals(PackageNameTextBox.Text, suggestedName, StringComparison.Ordinal))
            {
                _isUpdatingPackageNameInternally = true;
                try { PackageNameTextBox.Text = suggestedName; }
                finally { _isUpdatingPackageNameInternally = false; }
            }
        }

        UpdateDriveRecommendation();
        AddButton.IsEnabled = links.Count > 0;
    }

    private void OnDriveTypeDetected(string driveLetter, DriveStorageType type)
    {
        // The user may have changed the destination while detection was running.
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closed) UpdateDriveRecommendation();
        });
    }

    private void UpdateDriveRecommendation()
    {
        var downloadDir = DownloadPathTextBox.Text;
        if (string.IsNullOrWhiteSpace(downloadDir))
        {
            downloadDir = SettingsService.Instance.Settings.DefaultDownloadDirectory;
            if (string.IsNullOrWhiteSpace(downloadDir))
            {
                downloadDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
        }

        var isLowResourceRecommended = DriveHardwareDetector.IsLowResourceRecommended(downloadDir);
        RecommendedText.Visibility = isLowResourceRecommended ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PasteClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = GetInputText(_readClipboardData());
            if (text != null)
                LinksTextBox.Text = text;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Services.Localization.Loc.Format("Dialog_ClipboardReadErrorMessage", ex.Message), 
                Services.Localization.Loc.Get("Common_Error"), 
                MessageBoxButton.OK, 
                MessageBoxImage.Warning);
        }
    }

    private void AddLinks_Click(object sender, RoutedEventArgs e)
    {
        EnteredText = LinksTextBox.Text;
        CustomDownloadDirectory = DownloadPathTextBox.Text.Trim();
        AutoExtractArchives = AutoExtractCheckBox.IsChecked == true;
        LowResourceExtraction = LowResourceCheckBox.IsChecked == true;
        DeleteArchiveAfterExtraction = DeleteArchivesCheckBox.IsChecked == true;
        MoveArchiveToRecycleBin = RecycleArchivesCheckBox.IsChecked == true;

        DialogResult = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ThemeService.ApplyDarkTitleBar(this, ThemeService.Instance.IsDarkMode);
        ThemeService.Instance.ThemeChanged += UpdateTitleBarTheme;
        DriveHardwareDetector.DriveTypeDetected += OnDriveTypeDetected;
        UpdateDriveRecommendation();

        try
        {
            var settings = SettingsService.Instance.Settings;
            if (settings.AddLinksWindowWidth > 300) Width = settings.AddLinksWindowWidth;
            if (settings.AddLinksWindowHeight > 200) Height = settings.AddLinksWindowHeight;

            if (settings.AddLinksWindowLeft.HasValue && settings.AddLinksWindowTop.HasValue)
            {
                var virtualLeft = SystemParameters.VirtualScreenLeft;
                var virtualTop = SystemParameters.VirtualScreenTop;
                var virtualWidth = SystemParameters.VirtualScreenWidth;
                var virtualHeight = SystemParameters.VirtualScreenHeight;

                if (settings.AddLinksWindowLeft.Value >= virtualLeft - 50 &&
                    settings.AddLinksWindowLeft.Value < virtualLeft + virtualWidth - 50 &&
                    settings.AddLinksWindowTop.Value >= virtualTop - 50 &&
                    settings.AddLinksWindowTop.Value < virtualTop + virtualHeight - 50)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = settings.AddLinksWindowLeft.Value;
                    Top = settings.AddLinksWindowTop.Value;
                }
            }

            if (settings.IsAddLinksWindowMaximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
        catch { }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);

        try
        {
            var settings = SettingsService.Instance.Settings;
            if (WindowState == WindowState.Normal)
            {
                settings.AddLinksWindowWidth = Width;
                settings.AddLinksWindowHeight = Height;
                settings.AddLinksWindowLeft = Left;
                settings.AddLinksWindowTop = Top;
                settings.IsAddLinksWindowMaximized = false;
            }
            else if (WindowState == WindowState.Maximized)
            {
                settings.IsAddLinksWindowMaximized = true;
            }

            SettingsService.Instance.SaveSettings();
        }
        catch { }
    }

    private void UpdateTitleBarTheme(bool isDark)
    {
        ThemeService.ApplyDarkTitleBar(this, isDark);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        DriveHardwareDetector.DriveTypeDetected -= OnDriveTypeDetected;
        base.OnClosed(e);
        ThemeService.Instance.ThemeChanged -= UpdateTitleBarTheme;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape)
        {
            try
            {
                DialogResult = false;
            }
            catch (InvalidOperationException)
            {
                Close();
            }
            e.Handled = true;
        }
    }
}
