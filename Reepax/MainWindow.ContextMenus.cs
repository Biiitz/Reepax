using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Reepax.Models;
using Reepax.Services;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.Views;

namespace Reepax;

public partial class MainWindow
{
    private ContextMenu? _activeContextMenu;
    private DateTime _lastContextMenuClosedTime = DateTime.MinValue;

    private async void EditPackage_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package == null) return;
        await ShowEditPackageDialogAsync(package);
    }

    private async Task ShowEditPackageDialogAsync(DownloadPackage package)
    {
        if (ViewModel.IsBusy || package == null)
            return;

        if (_openAddLinksDialog != null)
        {
            _openAddLinksDialog.Activate();
            return;
        }

        var originalDirectory = package.SaveDirectory;
        var dialog = new AddLinksDialog(package);
        dialog.Owner = this;
        _openAddLinksDialog = dialog;
        dialog.Closed += (_, _) => _openAddLinksDialog = null;

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.EnteredText))
        {
            await ViewModel.EditPackageAsync(
                package,
                dialog.EnteredText,
                dialog.CustomPackageName,
                dialog.CustomDownloadDirectory,
                dialog.AutoExtractArchives,
                dialog.LowResourceExtraction,
                dialog.DeleteArchiveAfterExtraction,
                dialog.MoveArchiveToRecycleBin,
                originalDownloadDirectory: originalDirectory);
        }
    }

    private void AddLinksToPackage_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package == null) return;

        ShowAddLinksDialog(targetPackage: package);
    }

    private void ExportPackage_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var pkg = GetPackageFromSender(sender);
        if (pkg != null)
        {
            PackageExportImportService.ExportWithDialog(pkg, this);
        }
    }

    private DownloadPackage? GetPackageFromSender(object sender)
    {
        if ((sender as FrameworkElement)?.DataContext is DownloadPackage pkg1)
            return pkg1;

        if (((sender as FrameworkElement)?.Parent as ContextMenu)?.PlacementTarget is FrameworkElement fe && fe.DataContext is DownloadPackage pkg2)
            return pkg2;

        return ViewModel.SelectedPackage ?? ViewModel.Packages.FirstOrDefault(p => p.IsSelected);
    }

    private DownloadItem? GetItemFromSender(object sender)
    {
        if ((sender as FrameworkElement)?.DataContext is DownloadItem item1)
            return item1;

        if (((sender as FrameworkElement)?.Parent as ContextMenu)?.PlacementTarget is FrameworkElement fe && fe.DataContext is DownloadItem item2)
            return item2;

        return ViewModel.SelectedItem ?? ViewModel.Packages.SelectMany(p => p.Items).FirstOrDefault(i => i.IsSelected);
    }

    private void CopyPackageUrls_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null)
        {
            ViewModel.CopyPackageUrls(package);
        }
    }

    private async void PackageContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        _activeContextMenu = menu;

        var pkg = (menu.PlacementTarget as FrameworkElement)?.DataContext as DownloadPackage
                  ?? ViewModel.SelectedPackage
                  ?? ViewModel.Packages.FirstOrDefault(p => p.IsSelected);

        menu.DataContext = pkg;
        ViewModel.ResetPackageSortingCommand.NotifyCanExecuteChanged();
        var retryCleanupItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => (string?)item.Tag == "RetryArchiveCleanup");
        if (retryCleanupItem != null)
        {
            retryCleanupItem.Visibility = pkg?.HasPendingArchiveCleanup == true ? Visibility.Visible : Visibility.Collapsed;
            retryCleanupItem.IsEnabled = pkg != null && !pkg.IsExtracting &&
                !Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(pkg.Id);
        }
        var targets = pkg == null ? [] : ViewModel.GetPackagesForContextAction(pkg);
        var changePathItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => (string?)item.Tag == "ChangeDownloadPath");
        if (changePathItem != null)
            changePathItem.IsEnabled = ViewModel.CanChangeDownloadPaths(targets);

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Tag, "PackageColor")) is { } colors)
            UpdatePackageColors(colors, targets);

        var openPackageMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "OpenPackageMenuItem" || (string?)m.Tag == "OpenPackageMenuItem");
        if (openPackageMenuItem != null)
        {
            if (pkg != null)
            {
                bool exists = pkg.RefreshAndCheckExistsOnDisk();
                openPackageMenuItem.Visibility = exists ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                openPackageMenuItem.Visibility = Visibility.Collapsed;
            }
        }

        var extractMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "ExtractPackageMenuItem" || (string?)m.Tag == "ExtractPackageMenuItem");
        var pauseResumeMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "PauseResumeExtractionMenuItem" || (string?)m.Tag == "PauseResumeExtractionMenuItem");
        var cancelExtractMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "CancelExtractionMenuItem" || (string?)m.Tag == "CancelExtractionMenuItem");
        var passwordsMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => (string?)item.Tag == "ArchivePasswordsMenuItem");
        if (passwordsMenuItem != null) passwordsMenuItem.Visibility = Visibility.Collapsed;

        if (pkg != null)
        {
            bool isExtracting = Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(pkg.Id);
            bool isPaused = Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtractionPaused(pkg.Id);
            bool canExtract = Services.Extractor.ArchiveExtractionService.Instance.CanExtractPackage(pkg, allowReextract: true, ignorePasswordWait: true);
            if (passwordsMenuItem != null)
            {
                passwordsMenuItem.Visibility = canExtract ? Visibility.Visible : Visibility.Collapsed;
                passwordsMenuItem.IsEnabled = canExtract && !isExtracting;
            }

            if (isExtracting)
            {
                if (extractMenuItem != null) extractMenuItem.Visibility = Visibility.Collapsed;

                if (pauseResumeMenuItem != null)
                {
                    pauseResumeMenuItem.Visibility = Visibility.Visible;
                    pauseResumeMenuItem.Header = isPaused ? Loc.Get("Menu_ResumeExtraction") : Loc.Get("Menu_PauseExtraction");
                    if (pauseResumeMenuItem.Icon is System.Windows.Shapes.Path iconPath)
                    {
                        iconPath.Data = (Geometry)FindResource(isPaused ? "IconPlay" : "IconPause");
                    }
                }

                if (cancelExtractMenuItem != null)
                {
                    cancelExtractMenuItem.Visibility = Visibility.Visible;
                }
            }
            else
            {
                if (pauseResumeMenuItem != null) pauseResumeMenuItem.Visibility = Visibility.Collapsed;
                if (cancelExtractMenuItem != null) cancelExtractMenuItem.Visibility = pkg.RequiresArchivePassword ? Visibility.Visible : Visibility.Collapsed;

                // Only show "Extract Package" if the package can be cleanly extracted
                if (extractMenuItem != null)
                {
                    extractMenuItem.Visibility = canExtract
                        ? Visibility.Visible
                        : Visibility.Collapsed;

                    if (canExtract)
                    {
                        extractMenuItem.Header = pkg.IsExtracted
                            ? Loc.Get("Menu_ReextractPackage")
                            : Loc.Get("Menu_ExtractPackage");
                    }
                }
            }
        }
        else
        {
            if (extractMenuItem != null) extractMenuItem.Visibility = Visibility.Collapsed;
            if (pauseResumeMenuItem != null) pauseResumeMenuItem.Visibility = Visibility.Collapsed;
            if (cancelExtractMenuItem != null) cancelExtractMenuItem.Visibility = Visibility.Collapsed;
        }

        var par2MenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "Par2RepairMenuItem" || (string?)m.Tag == "Par2RepairMenuItem");
        var verificationSep = menu.Items.OfType<Separator>().FirstOrDefault(s => (string?)s.Tag == "VerificationSeparator");
        UpdatePar2Visibility(pkg?.HasPar2Files() == true);

        void UpdatePar2Visibility(bool hasPar2)
        {
            if (par2MenuItem != null)
                par2MenuItem.Visibility = hasPar2 ? Visibility.Visible : Visibility.Collapsed;
            if (verificationSep == null) return;
            bool hasExtractAction = (extractMenuItem?.Visibility == Visibility.Visible) ||
                (pauseResumeMenuItem?.Visibility == Visibility.Visible) || (retryCleanupItem?.Visibility == Visibility.Visible);
            verificationSep.Visibility = hasExtractAction || (par2MenuItem != null && hasPar2) ? Visibility.Visible : Visibility.Collapsed;
        }

        if (pkg == null) return;

        var unclipMenuItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "UnclipPackageMenuItem" || (string?)m.Tag == "UnclipPackageMenuItem");
        if (unclipMenuItem != null)
        {
            unclipMenuItem.Visibility = pkg.IsClipped ? Visibility.Visible : Visibility.Collapsed;
        }

        var unclipSep = menu.Items.OfType<Separator>().FirstOrDefault(s => (string?)s.Tag == "UnclipSeparator");
        if (unclipSep != null)
        {
            unclipSep.Visibility = pkg.IsClipped ? Visibility.Visible : Visibility.Collapsed;
        }

        if (par2MenuItem != null)
        {
            bool hasPar2 = await pkg.RefreshPar2AvailabilityAsync(force: true);
            if (menu.IsOpen && ReferenceEquals(menu.DataContext, pkg)) UpdatePar2Visibility(hasPar2);
        }
    }

    private static void UpdatePackageColors(MenuItem menu, DownloadPackage[] targets)
    {
        if (!menu.HasItems)
        {
            foreach (var color in Enum.GetValues<PackageColor>())
            {
                if (color == PackageColor.None) continue;
                var dot = new System.Windows.Shapes.Ellipse { Width = 12, Height = 12 };
                dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, Helpers.PackageColorMarker.BrushKey(color));
                menu.Items.Add(new MenuItem { Tag = color, Icon = dot });
            }

            var clear = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M1,7 A6,6 0 1 1 13,7 A6,6 0 1 1 1,7 M3,11 L11,3"),
                Width = 14, Height = 14, StrokeThickness = 1.4
            };
            clear.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextSecondaryBrush");
            menu.Items.Add(new MenuItem { Tag = PackageColor.None, Icon = clear, Margin = new Thickness(0, 3, 0, 0) });
        }

        menu.IsEnabled = targets.Length > 0;
        PackageColor? common = targets.Length > 0 && targets.All(p => p.MarkerColor == targets[0].MarkerColor)
            ? targets[0].MarkerColor : null;
        static string Label(PackageColor slot) => ThemeService.QuickColorName(slot, ThemeService.CustomQuickColor(slot));
        menu.InputGestureText = common.HasValue ? Label(common.Value) : Loc.Get("PackageColor_Mixed");
        if (menu.Icon is System.Windows.Shapes.Path tag)
            tag.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, common is null or PackageColor.None
                ? "TextPrimaryBrush" : Helpers.PackageColorMarker.BrushKey(common.Value));

        foreach (MenuItem choice in menu.Items)
        {
            choice.Header = Label((PackageColor)choice.Tag);
            if (choice.Icon is System.Windows.Shapes.Ellipse { Fill: SolidColorBrush fill } dot)
                dot.Stroke = Helpers.ColorHelper.NeedsSwatchEdge(fill.Color) ? Brushes.Gray : null;
            choice.IsChecked = (PackageColor)choice.Tag == common;
        }
    }

    private void PackageColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: DownloadPackage package } ||
            e.OriginalSource is not MenuItem { Tag: PackageColor color }) return;

        foreach (var target in ViewModel.GetPackagesForContextAction(package))
            target.MarkerColor = color;
    }

    private void PackageContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        _activeContextMenu = null;
        _lastContextMenuClosedTime = DateTime.UtcNow;
        _draggedPackage = null;
        _isDraggingPackage = false;
        ClearAllDropTargets();
    }

    private void ArchivePasswords_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null) _ = ViewModel.ManageArchivePasswordsCommand.ExecuteAsync(package);
    }

    private void ExtractPackage_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null && ViewModel != null)
        {
            _ = ViewModel.ExtractPackageCommand.ExecuteAsync(package);
        }
    }

    private void PauseResumeExtraction_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null && ViewModel != null)
        {
            ViewModel.TogglePackagePause(package);
        }
    }

    private void CancelExtraction_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null)
        {
            Services.Extractor.ArchiveExtractionService.Instance.CancelPackageExtraction(package);
            ViewModel.StatusSummary = Loc.Format("Status_ExtractionCancelledForPackage", package.Name);
        }
    }

    private void Par2Repair_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null && ViewModel != null)
        {
            _ = ViewModel.Par2RepairPackageCommand.ExecuteAsync(package);
        }
    }

    private void OpenPackageFolder_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package == null) return;

        if (!package.RefreshAndCheckExistsOnDisk())
        {
            ViewModel.StatusSummary = Loc.Format("Status_CannotOpenDownloadFolder", package.SaveDirectory ?? package.Name);
            return;
        }

        var dir = package.SaveDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
            ViewModel.StatusSummary = Loc.Format("Status_PackageFolderOpened", dir);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[OpenPackageFolder] Could not open directory: {dir}", ex);
            MessageBox.Show(
                this,
                Loc.Format("Status_CannotOpenFolder", ex.Message),
                Loc.Get("Dialog_ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void ChangeDownloadPath_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package == null) return;
        await ViewModel.ChangeContextDownloadPathsAsync(package, ChooseDownloadDestination);
    }

    private string? ChooseDownloadDestination()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.Get("Dialog_SelectDownloadDestination") };
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private async void CreateGameInstallFolder_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package == null) return;
        await ShowCreateInstallFolderDialogAsync(package);
    }

    private async Task ShowCreateInstallFolderDialogAsync(DownloadPackage package)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.Get("Dialog_SelectGameInstallDestinationDirTitle"),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return;

        var result = await GameInstallFolderService.CreateOrValidateGameInstallFolderAsync(package, dialog.FolderName);
        if (_isClosed) return;

        if (result.Status is GameInstallFolderStatus.Created or GameInstallFolderStatus.AlreadyExists)
        {
            ViewModel.StatusSummary = result.StatusMessage;
            MessageBox.Show(this, result.DialogMessage, result.DialogTitle, MessageBoxButton.OK,
                result.PathCopied ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        else if (result.Status == GameInstallFolderStatus.Failed)
        {
            MessageBox.Show(
                this,
                Loc.Format("Dialog_GameInstallFolderErrorMessage", package.Name, result.ErrorMessage ?? "Unbekannter Fehler"),
                Loc.Get("Dialog_GameInstallFolderErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void UnclipPackage_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null && package.IsClipped)
        {
            ViewModel.UnclipPackage(package);
        }
    }

    private void DeletePackage_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var package = GetPackageFromSender(sender);
        if (package != null)
            _ = ViewModel.DeleteFromDownloadListAsync(contextPackage: package);
    }

    private void RetryWithoutLegacyMd5_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: DownloadItem item } ||
            Services.Download.QueueManager.GetRetryableLegacyMd5(item) is not { } checksum)
            return;

        if (Views.ConfirmDialog.Show(Loc.Get("Menu_RetryWithoutLegacyMd5"),
                Loc.Format("Dialog_RetryWithoutLegacyMd5", item.FileName, checksum),
                confirmText: Loc.Get("Menu_Retry"), owner: this))
            ViewModel.RetryItemWithoutLegacyMd5(item, checksum);
    }

    private void CopyItemUrl_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var item = GetItemFromSender(sender);
        if (item != null)
        {
            ViewModel.CopyItemUrl(item);
        }
    }

    private void ItemContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        var item = (menu.PlacementTarget as FrameworkElement)?.DataContext as DownloadItem
                  ?? ViewModel.SelectedItem;
        menu.DataContext = item;

        var retryWithoutMd5 = menu.Items.OfType<MenuItem>().FirstOrDefault(m => (string?)m.Tag == "RetryWithoutLegacyMd5");
        if (retryWithoutMd5 != null)
            retryWithoutMd5.Visibility = Services.Download.QueueManager.GetRetryableLegacyMd5(item) != null
                ? Visibility.Visible : Visibility.Collapsed;

        var extractItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "ExtractArchiveItemMenuItem" || (string?)m.Tag == "ExtractArchiveItemMenuItem");
        if (extractItem != null)
        {
            var package = item != null ? ViewModel.Packages.FirstOrDefault(p => p.Items.Contains(item)) : null;
            bool isPkgExtracted = package != null && package.IsExtracted;

            bool canExtractItem = item != null && Services.Extractor.ArchiveExtractionService.Instance
                .CanExtractPackage(package, ignorePasswordWait: true, archiveItem: item);
            extractItem.Visibility = canExtractItem
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (canExtractItem)
            {
                extractItem.Header = isPkgExtracted
                    ? Loc.Get("Menu_ReextractPackage")
                    : Loc.Get("Menu_ExtractPackage");
            }
        }
    }

    private void OpenItemInBrowser_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var item = GetItemFromSender(sender);
        if (item != null) ViewModel.OpenItemsInDefaultBrowser(item);
    }

    private void ExtractItem_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var item = GetItemFromSender(sender);
        if (item == null) return;

        var package = ViewModel.Packages.FirstOrDefault(p => p.Items.Contains(item));
        if (package != null && Services.Extractor.ArchiveExtractionService.Instance
            .CanExtractPackage(package, ignorePasswordWait: true, archiveItem: item))
        {
            _ = ViewModel.ExtractPackageCommand.ExecuteAsync(package);
        }
    }

    private void ShowItemInExplorer_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var item = GetItemFromSender(sender);
        if (item == null) return;

        var path = item.SaveFilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            var package = ViewModel.Packages.FirstOrDefault(p => p.Items.Contains(item));
            if (package != null && !string.IsNullOrWhiteSpace(package.SaveDirectory) && !string.IsNullOrWhiteSpace(item.FileName))
            {
                path = Path.Combine(package.SaveDirectory, item.FileName);
            }
            else if (package != null && !string.IsNullOrWhiteSpace(package.SaveDirectory))
            {
                path = package.SaveDirectory;
            }
        }

        if (!ShowFileInExplorer(path) && ViewModel != null)
        {
            ViewModel.StatusSummary = Loc.Format("Status_CannotOpenFolder", path ?? item.FileName);
        }
    }

    internal static bool ShowFileInExplorer(string? filePath, Action<System.Diagnostics.ProcessStartInfo>? processLauncher = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        try
        {
            var cleanPath = filePath.Trim().Trim('\"');
            if (string.IsNullOrWhiteSpace(cleanPath))
                return false;

            string? targetDirectory = null;
            bool selectFile = false;

            if (File.Exists(cleanPath))
            {
                selectFile = true;
            }
            else if (Directory.Exists(cleanPath))
            {
                targetDirectory = cleanPath;
            }
            else
            {
                try
                {
                    var parentDir = Path.GetDirectoryName(cleanPath);
                    if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
                    {
                        targetDirectory = parentDir;
                    }
                }
                catch
                {
                    // Invalid path format
                }
            }

            if (!selectFile && targetDirectory == null)
            {
                return false;
            }

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = selectFile
                    ? $"/select,\"{Path.GetFullPath(cleanPath)}\""
                    : $"\"{Path.GetFullPath(targetDirectory!)}\"",
                UseShellExecute = true
            };

            if (processLauncher != null)
            {
                processLauncher(psi);
            }
            else
            {
                try
                {
                    System.Diagnostics.Process.Start(psi);
                }
                catch
                {
                    System.Diagnostics.Process.Start("explorer.exe", psi.Arguments);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"[ShowFileInExplorer] Failed to open explorer for '{filePath}'", ex);
            return false;
        }
    }

    private void DeleteItem_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        var item = GetItemFromSender(sender);
        if (item != null)
            _ = ViewModel.DeleteFromDownloadListAsync(contextItem: item);
    }
}
