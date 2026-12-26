using System.IO;
using System.Windows;
using Reepax.Models;
using Reepax.Services.Extractor;
using Reepax.Services.Storage;
using Reepax.ViewModels;
using Reepax.Views;

namespace Reepax;

public partial class MainWindow
{
    private bool OnClipboardLinksDetected(List<string> urls)
    {
        if (urls == null || urls.Count == 0) return false;
        if (!ViewModel.EnableClipboardMonitor) return false;
        if (!ViewModel.CanOpenAddLinks) return false;

        var prefill = string.Join(Environment.NewLine, urls);

        if (!IsVisible)
        {
            Services.SystemIntegration.TrayIconService.Instance.RestoreMainWindow();
        }
        else if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        return ShowAddLinksDialog(prefill, skipExistingLinks: true);
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        if (!ViewModel.CanOpenAddLinks)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.Text) ||
            e.Data.GetDataPresent(DataFormats.UnicodeText) ||
            e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!ViewModel.CanOpenAddLinks)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadItem"))
        {
            // If dragging an item and cursor is over TreeListScrollViewer, keep Move cursor steady
            if (TreeListScrollViewer != null)
            {
                Point pt = e.GetPosition(TreeListScrollViewer);
                if (pt.X >= 0 && pt.Y >= 0 && pt.X <= TreeListScrollViewer.ActualWidth && pt.Y <= TreeListScrollViewer.ActualHeight)
                {
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                    return;
                }
            }

            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var pkg = e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage;
            if (pkg != null && pkg.IsClipped)
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
                return;
            }

            // Normal package dragging over TreeListScrollViewer
            if (TreeListScrollViewer != null)
            {
                Point pt = e.GetPosition(TreeListScrollViewer);
                if (pt.X >= 0 && pt.Y >= 0 && pt.X <= TreeListScrollViewer.ActualWidth && pt.Y <= TreeListScrollViewer.ActualHeight)
                {
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                    return;
                }
            }

            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.Text) ||
            e.Data.GetDataPresent(DataFormats.UnicodeText) ||
            e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        // Reset effects
    }

    private AddLinksDialog? _openAddLinksDialog;

    private static bool IsExternalDropData(IDataObject data)
    {
        if (data == null)
            return false;

        if (data.GetDataPresent("Reepax.DownloadPackage") || data.GetDataPresent("Reepax.DownloadItem"))
            return false;

        return data.GetDataPresent(DataFormats.Text) ||
               data.GetDataPresent(DataFormats.UnicodeText) ||
               data.GetDataPresent(DataFormats.Html) ||
               data.GetDataPresent("UniformResourceLocatorW") ||
               data.GetDataPresent("UniformResourceLocator") ||
               data.GetDataPresent("text/x-moz-url") ||
               data.GetDataPresent(DataFormats.FileDrop);
    }

    private void ProcessExternalDrop(DragEventArgs e, DownloadPackage? targetPackage = null)
    {
        if (!ViewModel.CanOpenAddLinks)
            return;

        e.Handled = true;
        ClearAllDropTargets();

        string? droppedText = null;
        string[]? droppedFiles = null;

        try
        {
            // Extract destination URLs directly (handles HTML anchor hrefs, UniformResourceLocatorW, etc.)
            var extractedUrls = LinkExtractor.ExtractUrlsFromDataObject(e.Data);
            if (extractedUrls.Count > 0)
            {
                droppedText = string.Join(Environment.NewLine, extractedUrls);
            }
            else if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                {
                    droppedFiles = files;
                }
            }
            else if (e.Data.GetDataPresent(DataFormats.Text))
            {
                droppedText = e.Data.GetData(DataFormats.Text) as string;
            }
            else if (e.Data.GetDataPresent(DataFormats.UnicodeText))
            {
                droppedText = e.Data.GetData(DataFormats.UnicodeText) as string;
            }
        }
        catch (Exception ex)
        {
            var message = ex.Message;
            Dispatcher.BeginInvoke(new Action(() =>
                MessageBox.Show(Services.Localization.Loc.Format("Dialog_DropErrorMessage", message), Services.Localization.Loc.Get("Dialog_DropErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning)));
            return;
        }

        // Remaining tasks (file reading, link handling) only after returning from OLE callback.
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (!ViewModel.CanOpenAddLinks) return;
                if (droppedFiles != null && droppedFiles.Length > 0)
                {
                    droppedText = await ProcessDroppedFilesAsync(droppedFiles);
                }

                if (ViewModel.CanOpenAddLinks && !string.IsNullOrWhiteSpace(droppedText))
                {
                    if (targetPackage != null)
                    {
                        // Direct drop into package: add directly without opening popup dialog
                        ViewModel.AddLinksToPackage(targetPackage, droppedText);
                    }
                    else
                    {
                        ShowAddLinksDialog(droppedText);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(Services.Localization.Loc.Format("Dialog_DropErrorMessage", ex.Message), Services.Localization.Loc.Get("Dialog_DropErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }));
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!ViewModel.CanOpenAddLinks)
            return;

        if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var pkg = e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage;
            if (pkg != null && pkg.IsClipped)
            {
                e.Handled = true;
                ClearAllDropTargets();
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    ViewModel.UnclipPackage(pkg);
                });
                return;
            }
            return;
        }

        if (IsExternalDropData(e.Data))
        {
            ProcessExternalDrop(e);
        }
    }

    internal async Task<string?> ProcessDroppedFilesAsync(string[] files)
    {
        await ViewModel.ImportPackageArgumentsAsync(files);
        var otherFiles = files.Where(file => !PackageExportImportService.IsSupportedPackageFile(file)).ToArray();
        return otherFiles.Length == 0 ? null : await Task.Run(() => ReadDroppedFiles(otherFiles));
    }

    internal static string ReadDroppedFiles(string[] files)
    {
        var textBuilder = new System.Text.StringBuilder();
        const long maxSizeBytes = 5 * 1024 * 1024; // 5 MB
        foreach (var file in files)
        {
            if (File.Exists(file))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length > 0 && fi.Length <= maxSizeBytes)
                    {
                        textBuilder.AppendLine(File.ReadAllText(file));
                    }
                }
                catch { }
            }
        }
        return textBuilder.ToString();
    }


    private bool ShowAddLinksDialog(string? prefill = null, DownloadPackage? targetPackage = null, bool skipExistingLinks = false)
    {
        if (ViewModel.SelectedMainTab != AppMainTab.Downloads) return false;
        if (ViewModel.IsRemovalInProgress)
        {
            ShowAddLinksAfterRemoval(prefill, targetPackage);
            return true;
        }
        if (!ViewModel.CanOpenAddLinks)
            return false;

        // Already open dialog: avoid second modal window — append dropped text instead.
        if (_openAddLinksDialog != null)
        {
            if (!string.IsNullOrWhiteSpace(prefill))
            {
                _openAddLinksDialog.AppendText(prefill, skipExistingLinks);
            }
            _openAddLinksDialog.Activate();
            return true;
        }

        var dialog = targetPackage != null
            ? new AddLinksDialog(prefill, targetPackage, isAddingLinksToExisting: true)
            : new AddLinksDialog(prefill);
        dialog.Owner = this;

        _openAddLinksDialog = dialog;
        dialog.Closed += (_, _) => _openAddLinksDialog = null;

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.EnteredText))
        {
            if (targetPackage != null)
            {
                ViewModel.AddLinksToPackage(targetPackage, dialog.EnteredText);
            }
            else
            {
                ViewModel.AddLinksFromText(
                    dialog.EnteredText,
                    dialog.CustomPackageName,
                    dialog.AutoExtractArchives,
                    dialog.LowResourceExtraction,
                    dialog.CustomDownloadDirectory,
                    dialog.DeleteArchiveAfterExtraction,
                    dialog.MoveArchiveToRecycleBin);
            }
        }
        return true;
    }

    private void AddLinks_Click(object sender, RoutedEventArgs e)
    {
        ShowAddLinksDialog();
    }
}
