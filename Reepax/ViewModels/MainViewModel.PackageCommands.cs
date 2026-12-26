using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    public void StartRenamePackage(DownloadPackage? package)
    {
        if (package != null && !IsRemovalInProgress)
        {
            package.IsEditing = true;
        }
    }

    [RelayCommand]
    public void StartRenameItem(DownloadItem? item)
    {
        if (item != null && !IsRemovalInProgress)
        {
            item.IsEditing = true;
        }
    }

    [RelayCommand]
    public void OpenPackageFolder(DownloadPackage? package)
    {
        RunWhenCleanupPathsAvailable(() => OpenPackageFolderCore(package));
    }

    private void OpenPackageFolderCore(DownloadPackage? package)
    {
        if (package == null)
            return;

        try
        {
            if (!package.RefreshAndCheckExistsOnDisk())
            {
                StatusSummary = Loc.Format("Status_CannotOpenDownloadFolder", package.SaveDirectory ?? package.Name);
                return;
            }

            var dir = package.SaveDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
            StatusSummary = Loc.Format("Status_PackageFolderOpened", dir);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the package folder", ex);
            StatusSummary = Loc.Format("Status_CannotOpenFolder", ex.Message);
        }
    }

    [RelayCommand]
    public async Task ExtractPackageAsync(DownloadPackage? package)
    {
        package ??= SelectedPackage;
        if (package == null) return;

        var extractor = Services.Extractor.ArchiveExtractionService.Instance;
        if (package.IsExtracting || extractor.IsPackageExtracting(package.Id))
        {
            return;
        }

        var plan = extractor.PrepareManualPackageExtraction(package);
        if (plan == null)
        {
            StatusSummary = Loc.Get("Status_NoExtractableArchivesFound");
            return;
        }

        bool forceReextract = package.IsExtracted;
        bool confirmCleanup = plan.Sources.Length > 1 && (plan.Cleanup.Delete || plan.Cleanup.Recycle);
        if (forceReextract || confirmCleanup)
        {
            string message = forceReextract ? Loc.Format("Dialog_ReextractMessage", package.Name) : string.Empty;
            if (confirmCleanup)
            {
                string cleanupMessage = Loc.Format(plan.Cleanup.Recycle
                    ? "Dialog_ExtractMultipleRecycleMessage" : "Dialog_ExtractMultipleDeleteMessage", package.Name, plan.Sources.Length);
                message = forceReextract ? message + "\n\n" + cleanupMessage : cleanupMessage;
                if (plan.Cleanup.DeletePar2) message += "\n\n" + Loc.Get("Dialog_ExtractMultiplePar2Message");
            }
            bool confirmed = Views.ConfirmDialog.Show(
                Loc.Get(forceReextract ? "Dialog_ReextractTitle" : "Menu_ExtractPackage"),
                message,
                confirmText: Loc.Get("Common_Yes"),
                cancelText: Loc.Get("Common_No"),
                isDanger: confirmCleanup);

            if (!confirmed)
            {
                StatusSummary = forceReextract ? Loc.Get("Status_CompletedAndExtracted") : package.StatusMessage;
                return;
            }
        }

        while (true)
        {
            StatusSummary = Loc.Format("Status_ExtractingPackage", package.Name);
            bool extracted = await extractor.ExtractManualPackageAsync(package, plan, forceReextract);
            StatusSummary = package.StatusMessage;
            if (extracted || !package.RequiresArchivePassword || !ShowArchivePasswords(package)) break;
            forceReextract = false;
        }
        StatusSummary = package.StatusMessage;
    }

    [RelayCommand]
    public async Task Par2RepairPackageAsync(DownloadPackage? package)
    {
        package ??= SelectedPackage;
        if (package == null) return;

        bool? hasParity = null;
        bool repairCompleted = false;
        try
        {
            if (!await Services.Verification.Par2RepairService.Instance.ProcessPackagePar2Async(
                package,
                msg => { if (hasParity == true) package.StatusMessage = msg; },
                pct => package.StatusMessage = Loc.Format("Status_Par2Repairing", pct.ToString("0.0")),
                ct: default, confirmLooseRepair: ConfirmLoosePar2Repair, selectionResolved: available =>
                {
                    hasParity = available;
                    package.SetPar2StepAvailability(available);
                    if (!available)
                    {
                        StatusSummary = Loc.Get("Status_NoPar2FilesFound");
                        return;
                    }

                    StatusSummary = Loc.Get("Status_Par2Verifying");
                    package.SetNextTaskRunning("Par2");
                }))
                return;

            if (hasParity != true) return;
            if (package.RequiresArchivePassword)
                Services.Extractor.ArchiveExtractionService.Instance.InvalidatePackageArchivePasswords(package);
            package.SetNextTaskDone("Par2");
            StatusSummary = package.StatusMessage;
            repairCompleted = true;
        }
        finally
        {
            if (hasParity != false && !repairCompleted)
            {
                package.SetNextTaskFailed("Par2");
                StatusSummary = Loc.Get("Status_Par2RepairFailedGeneric");
            }
        }

        static bool ConfirmLoosePar2Repair(string index, IReadOnlyList<string> targets)
        {
            string directory = Path.GetDirectoryName(index)!;
            string files = string.Join(Environment.NewLine, targets.Select(path => Path.GetRelativePath(directory, path)));
            return Views.ConfirmDialog.Show(Loc.Get("Dialog_ConfirmLoosePar2Repair_Title"),
                Loc.Format("Dialog_ConfirmLoosePar2Repair_Message", Path.GetFileName(index), files), isDanger: true);
        }
    }

    [RelayCommand]
    public void OpenItemFolder(DownloadItem? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.SaveFilePath))
            return;

        try
        {
            var dir = Path.GetDirectoryName(item.SaveFilePath);
            if (string.IsNullOrWhiteSpace(dir))
                return;

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(item.SaveFilePath))
            {
                Process.Start("explorer.exe", $"/select,\"{item.SaveFilePath}\"");
            }
            else
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{dir}\"",
                        UseShellExecute = true
                    });
                }
                catch
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = dir,
                        UseShellExecute = true
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[MainViewModel] Could not open the file folder", ex);
            StatusSummary = Loc.Format("Status_CannotOpenFolder", ex.Message);
        }
    }

    [RelayCommand]
    public void CopyItemUrl(DownloadItem? item)
    {
        if (item != null)
        {
            try
            {
                var urlToCopy = !string.IsNullOrWhiteSpace(item.DirectDownloadUrl) ? item.DirectDownloadUrl : item.OriginalUrl;
                if (!string.IsNullOrWhiteSpace(urlToCopy))
                {
                    SafeSetClipboardText(urlToCopy, Loc.Get("Status_DirectLinkCopied"));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[MainViewModel] Could not copy the item URL", ex);
                StatusSummary = Loc.Format("Status_CopyFailed", ex.Message);
            }
        }
    }

    [RelayCommand]
    public void CopyPackageUrls(DownloadPackage? package)
    {
        if (package != null && package.Items.Count > 0)
        {
            try
            {
                var urls = string.Join(Environment.NewLine, package.Items.ToArray()
                    .Select(i => !string.IsNullOrWhiteSpace(i.DirectDownloadUrl) ? i.DirectDownloadUrl : i.OriginalUrl)
                    .Where(u => !string.IsNullOrWhiteSpace(u)));
                if (!string.IsNullOrWhiteSpace(urls))
                {
                    SafeSetClipboardText(urls, Loc.Format("Status_PackageLinksCopied", package.Items.Count));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[MainViewModel] Could not copy the package URLs", ex);
                StatusSummary = Loc.Format("Status_CopyFailed", ex.Message);
            }
        }
    }

    [RelayCommand]
    public void ExportPackage(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (package.Status == DownloadStatus.Completed)
        {
            StatusSummary = Loc.Get("Dialog_ExportAlreadyCompletedMessage");
            return;
        }

        PackageExportImportService.ExportWithDialog(package);
    }

    internal Func<Microsoft.Win32.OpenFileDialog, string[]> PickPackageFiles { get; set; } =
        dialog => dialog.ShowDialog() == true ? dialog.FileNames : [];

    internal Action<string> PackageImportFailureNotification { get; set; } = message =>
    {
        if (DownloadPersistenceService.IsTestEnvironment) return;
        SafeInvoke(() =>
        {
            string title = Loc.Get("Shortcut_ImportPackage_Title");
            if (Application.Current?.MainWindow is { IsVisible: true } owner)
                MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    };

    [RelayCommand]
    public async Task ImportPackage()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        var openDialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Get("Shortcut_ImportPackage_Title"),
            Filter = Loc.Get("Dialog_PackageFilter"),
            DefaultExt = PackageExportImportService.FileExtension,
            Multiselect = true
        };

        await ImportPackageFilesAsync(PickPackageFiles(openDialog));
    }

    internal Task ImportPackageArgumentsAsync(IEnumerable<string> arguments) =>
        ImportPackageFilesAsync(arguments.Where(PackageExportImportService.IsSupportedPackageFile));

    private async Task ImportPackageFilesAsync(IEnumerable<string> files)
    {
        var failures = new List<(string Name, string Key)>();
        int index = 0;
        foreach (string file in files)
        {
            index++;
            var result = await PackageExportImportService.ImportWithResultAsync(file, this);
            if (result.ErrorKey == null) continue;

            string name = Path.GetFileName(file);
            string label = $"#{index}";
            if (!string.IsNullOrWhiteSpace(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                !file.Contains("://", StringComparison.Ordinal))
                label += $" {name}";
            failures.Add((label, result.ErrorKey));
        }

        if (failures.Count == 0) return;
        var lines = failures.Select(failure => $"{failure.Name} — {Loc.Get(failure.Key)}");
        PackageImportFailureNotification(Loc.Get("Import_RejectedFiles") + Environment.NewLine +
            string.Join(Environment.NewLine, lines));
    }
}
