using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Converters;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.Services.Download;
using Reepax.Services.Extractor;
using Reepax.Services.Localization;
using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.Services.Verification;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenAddLinks))]
    [NotifyCanExecuteChangedFor(nameof(OpenAddLinksCommand))]
    private bool _isRemovalInProgress;
    private TaskCompletionSource<bool>? _removalFinished;

    internal Task WaitForRemovalAsync() => _removalFinished?.Task ?? Task.CompletedTask;

    internal Func<Action, Task> DiskCleanupRunner { get; set; } = action => Task.Run(action);
    internal Func<string?, (bool Confirmed, bool DeleteFiles, bool RecycleFiles)>? CleanupConfirmationOverride { get; set; }
    internal Action<string> CleanupFailureNotification { get; set; } = message =>
    {
        if (!DownloadPersistenceService.IsTestEnvironment)
            SafeInvoke(() => System.Windows.MessageBox.Show(message, Loc.Get("Dialog_ErrorTitle"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning));
    };

    partial void OnIsRemovalInProgressChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanClearCompleted));
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        ClearCompletedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public Task RemovePackage(DownloadPackage? package) => RemovePackage(package, null);

    public Task RemovePackage(DownloadPackage? package, bool? deleteFilesFromDisk)
        => package == null ? Task.CompletedTask : RemoveSelectionAsync(new[] { package }, Array.Empty<DownloadItem>(), deleteFilesFromDisk);

    [RelayCommand]
    public Task RemoveItem(DownloadItem? item) => RemoveItem(item, null);

    public Task RemoveItem(DownloadItem? item, bool? deleteFilesFromDisk)
        => item == null ? Task.CompletedTask : RemoveSelectionAsync(Array.Empty<DownloadPackage>(), new[] { item }, deleteFilesFromDisk);

    [RelayCommand(CanExecute = nameof(CanDeleteSelected))]
    public Task DeleteSelected() => DeleteFromDownloadListAsync();

    private IEnumerable<DownloadPackage> EnumerateVisiblePackages() => DownloadListProjection.EnumeratePackages(RootPackages);

    internal Task DeleteFromDownloadListAsync(DownloadPackage? contextPackage = null, DownloadItem? contextItem = null)
    {
        if (SelectedMainTab != AppMainTab.Downloads || IsRemovalInProgress)
            return Task.CompletedTask;

        var visible = EnumerateVisiblePackages().ToArray();
        var visibleItems = visible.Where(package => package.IsExpanded).SelectMany(package => package.Items);
        if (contextPackage != null)
        {
            if (!visible.Contains(contextPackage)) return Task.CompletedTask;
            if (!contextPackage.IsSelected)
                return RemoveSelectionAsync([contextPackage], [], null, visibleOnly: true);
        }
        if (contextItem != null)
        {
            if (!visibleItems.Contains(contextItem)) return Task.CompletedTask;
            if (!contextItem.IsSelected)
                return RemoveSelectionAsync([], [contextItem], null, visibleOnly: true);
        }

        var packages = visible.Where(package => package.IsSelected).ToList();
        var items = visible.Where(package => package.IsExpanded && !package.IsSelected)
            .SelectMany(package => package.Items).Where(item => item.IsSelected).Distinct().ToList();
        if (packages.Count == 0 && items.Count == 0)
        {
            if (SelectedItem is { } item && visibleItems.Contains(item))
                items.Add(item);
            else if (SelectedPackage is { } package && visible.Contains(package))
                packages.Add(package);
        }
        return RemoveSelectionAsync(packages, items, null, visibleOnly: true);
    }

    private bool AreRemovalTargetsVisible(IReadOnlyCollection<DownloadPackage> packages, IReadOnlyCollection<DownloadItem> items)
    {
        if (SelectedMainTab != AppMainTab.Downloads) return false;

        var visible = EnumerateVisiblePackages().ToHashSet();
        if (!packages.All(visible.Contains)) return false;
        if (items.Count == 0) return true;

        var visibleItems = visible.Where(package => package.IsExpanded).SelectMany(package => package.Items).ToHashSet();
        return items.All(visibleItems.Contains);
    }

    private async Task RemoveSelectionAsync(IReadOnlyCollection<DownloadPackage> selectedPackages, IReadOnlyCollection<DownloadItem> selectedItems,
        bool? deleteFilesFromDisk, bool visibleOnly = false)
    {
        if (IsRemovalInProgress || selectedPackages.Count + selectedItems.Count == 0)
            return;
        if (selectedPackages.Any(package => !Packages.Contains(package)) ||
            selectedItems.Any(item => !Packages.Any(package => package.Items.Contains(item))))
            return;

        _removalFinished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IsRemovalInProgress = true;
        using var countdownSuspension = PostDownloadActionService.Instance.SuspendCountdown();
        var targets = selectedPackages.SelectMany(package => package.Items).Concat(selectedItems).Distinct().ToArray();
        var affectedPackages = selectedPackages.Concat(Packages.Where(package => selectedItems.Any(package.Items.Contains))).Distinct().ToArray();
        bool reserved = false;
        bool removed = false;
        bool moveToRecycleBin = false;
        bool recoveredPathsConfirmed = false;
        try
        {
            CleanupSnapshot? preview = null;
            bool deleteFiles = deleteFilesFromDisk ?? false;
            if (!deleteFilesFromDisk.HasValue)
            {
                using (await PackagePathOperationGate.Instance.EnterAsync())
                {
                    preview = CaptureCleanupSnapshot(selectedPackages, selectedItems);
                    await DiskCleanupRunner(() => preview.Scan());
                    ApplyHealedPaths(preview, affectedPackages);
                }
                if (visibleOnly && !AreRemovalTargetsVisible(selectedPackages, selectedItems))
                    return;
                if (!ConfirmCleanup(preview, selectedPackages, selectedItems, out deleteFiles, out moveToRecycleBin))
                    return;
                if (deleteFiles && preview.HasUnconfirmedPaths)
                {
                    recoveredPathsConfirmed = ConfirmRecoveredCleanupPaths(preview);
                    if (!recoveredPathsConfirmed)
                    {
                        StatusSummary = Loc.Get("Status_CleanupUnconfirmedPath");
                        return;
                    }
                }
            }

            if (visibleOnly && !AreRemovalTargetsVisible(selectedPackages, selectedItems))
                return;

            var completionStop = _queueManager.StopCompletionsForRemovalAsync(targets);
            reserved = true;
            var downloadStops = targets.Select(item => DownloadEngine.Instance.CancelOrPauseDownload(item.Id)).Where(task => task != null).Cast<Task>().ToArray();
            var nativeStop = _queueManager.StopNativeTransfersForRemovalAsync(targets);
            var pathStop = _queueManager.WaitForPathOperationsAsync(targets);
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var extractionStop = deleteFiles ? StopSelectedExtractionsAsync(selectedPackages, selectedItems, stopTimeout.Token) : Task.CompletedTask;
            var stop = Task.WhenAll(downloadStops.Append(completionStop).Append(nativeStop).Append(pathStop).Append(extractionStop));
            try
            {
                await stop.WaitAsync(stopTimeout.Token);
            }
            catch
            {
                await completionStop;
                _ = stop.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }

            foreach (var item in targets)
            {
                if (item.Status is DownloadStatus.Queued or DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha or DownloadStatus.WaitingForBrowser)
                {
                    item.Status = DownloadStatus.Paused;
                    item.StatusMessage = Loc.Get("Status_Paused");
                }
            }
            _queueManager.CloseBrowserWindowsForItems(targets);

            if (deleteFiles)
            {
                while (true)
                {
                    Task[] repairsToWait;
                    using (await PackagePathOperationGate.Instance.EnterAsync(stopTimeout.Token))
                    {
                        var current = CaptureCleanupSnapshot(selectedPackages, selectedItems);
                        await DiskCleanupRunner(() => current.Scan());
                        if (preview != null && (!preview.HasSameSelectionPaths(current) ||
                            (preview.Files.Count == 0 && current.Files.Count > 0)))
                        {
                            StatusSummary = Loc.Get("Status_CleanupChanged");
                            return;
                        }
                        if (current.HasUnconfirmedPaths && !recoveredPathsConfirmed)
                        {
                            StatusSummary = Loc.Get("Status_CleanupUnconfirmedPath");
                            return;
                        }
                        var extractingIds = current.Packages.Where(package => package.IsExtracting).Select(package => package.Id);
                        if (current.GetConflictingOperationIds(extractingIds).Count > 0)
                        {
                            StatusSummary = Loc.Get("Status_CleanupBusy");
                            return;
                        }
                        var repairs = Par2RepairService.Instance.GetActiveRepairs();
                        var conflicts = current.GetConflictingOperationIds(repairs.Keys, repairs);
                        repairsToWait = conflicts.Select(id => repairs[id].Finished).ToArray();
                        if (repairsToWait.Length == 0)
                        {
                            if (recoveredPathsConfirmed)
                                current.ConfirmRecoveredPaths();
                            bool changed = false;
                            await DiskCleanupRunner(() =>
                            {
                                if (!current.StillOwnsDownloadFiles())
                                {
                                    changed = true;
                                    return;
                                }
                                if (moveToRecycleBin)
                                    current.Recycle(RecyclePaths);
                                else
                                    current.Delete();
                            });
                            if (changed)
                            {
                                StatusSummary = Loc.Get("Status_CleanupChanged");
                                return;
                            }
                            ApplyHealedPaths(current, affectedPackages);
                            RemoveSelectionFromUi(selectedPackages, selectedItems);
                            removed = true;
                            break;
                        }
                    }
                    await Task.WhenAll(repairsToWait).WaitAsync(stopTimeout.Token);
                }
            }
            else
            {
                // An in-flight cleanup must release its paths before a list-only removal returns.
                using var lease = affectedPackages.Any(package => package.IsExtracting && package.HasPendingArchiveCleanup)
                    ? await PackagePathOperationGate.Instance.EnterAsync(stopTimeout.Token) : null;
                RemoveSelectionFromUi(selectedPackages, selectedItems);
                removed = true;
            }
        }
        catch (Exception ex)
        {
            if (moveToRecycleBin)
                AppLogger.Warn("[MainViewModel] Could not recycle the selected downloads.");
            else
                AppLogger.Warn($"[MainViewModel] Could not remove the selected downloads", ex);
            StatusSummary = !moveToRecycleBin && ex is FileCleanupException cleanupFailure
                ? Loc.Format("Status_CleanupIncomplete", cleanupFailure.RemainingPaths.Count)
                : Loc.Get(moveToRecycleBin ? "Status_RecycleFailed" : "Status_CleanupFailed");
            if (!moveToRecycleBin && ex is FileCleanupException)
                CleanupFailureNotification(StatusSummary);
        }
        finally
        {
            if (reserved)
            {
                _ = _queueManager.ReleaseItemsFromRemovalAsync(targets, removed);
                foreach (var package in affectedPackages.Where(Packages.Contains))
                    LinkMetadataResolverService.TryUpdatePackageName(package);
            }
            IsRemovalInProgress = false;
            _removalFinished?.TrySetResult(true);
            if (_queueManager.IsRunning)
                _queueManager.ProcessQueue();
        }
    }

    private async Task StopSelectedExtractionsAsync(IReadOnlyCollection<DownloadPackage> selectedPackages, IReadOnlyCollection<DownloadItem> selectedItems, CancellationToken cancellationToken)
    {
        var packages = selectedPackages.Concat(Packages.Where(package => selectedItems.Any(package.Items.Contains))).Distinct().ToArray();
        while (packages.Any(package => ArchiveExtractionService.Instance.IsPackageExtracting(package.Id)))
        {
            foreach (var package in packages)
                ArchiveExtractionService.Instance.CancelPackageExtraction(package.Id);
            await Task.Delay(50, cancellationToken);
        }
    }

    private CleanupSnapshot CaptureCleanupSnapshot(IReadOnlyCollection<DownloadPackage> selectedPackages, IReadOnlyCollection<DownloadItem> selectedItems)
    {
        var packages = Packages.Select(package => package.CreateDiskCleanupSnapshot()).ToList();
        var selectedPackageIds = selectedPackages.Select(package => package.Id).ToHashSet();
        var selectedItemIds = selectedItems.Select(item => item.Id).ToHashSet();
        return new CleanupSnapshot(packages, selectedPackageIds, selectedItemIds);
    }

    private static void ApplyHealedPaths(CleanupSnapshot snapshot, IReadOnlyCollection<DownloadPackage> selectedPackages)
    {
        bool changed = false;
        foreach (var package in selectedPackages)
        {
            var copy = snapshot.Packages.FirstOrDefault(candidate => candidate.Id == package.Id);
            if (copy == null)
                continue;
            if (copy.RequiresRecoveredPathConfirmation != package.RequiresRecoveredPathConfirmation)
            {
                package.RequiresRecoveredPathConfirmation = copy.RequiresRecoveredPathConfirmation;
                changed = true;
            }
            if (string.Equals(copy.SaveDirectory, package.SaveDirectory, StringComparison.Ordinal))
                continue;
            package.SaveDirectory = copy.SaveDirectory;
            foreach (var item in package.Items)
            {
                var itemCopy = copy.Items.FirstOrDefault(candidate => candidate.Id == item.Id);
                if (itemCopy != null)
                    item.SaveFilePath = itemCopy.SaveFilePath;
            }
            changed = true;
        }
        if (changed)
            DownloadPersistenceService.Instance.RequestSave();
    }

    private bool ConfirmCleanup(CleanupSnapshot preview, IReadOnlyCollection<DownloadPackage> packages, IReadOnlyCollection<DownloadItem> items, out bool deleteFiles, out bool recycleFiles)
    {
        string? option = null;
        string title;
        string message;
        int count = packages.Count + items.Count;
        if (packages.Count == 1 && items.Count == 0)
        {
            title = Loc.Get("Dialog_DeletePackageTitle");
            message = Loc.Format("Dialog_DeletePackageMessage", packages.First().Name);
            if (preview.Files.Count == 0 && preview.HasEmptyPackageDirectory)
                option = Loc.Get("Dialog_DeleteEmptyPackageDirectory");
            else if (preview.Files.Count == 1)
                option = Loc.Format("Dialog_DeletePackageOptionSingleFile", BytesToHumanReadableConverter.FormatBytes(preview.Size));
            else if (preview.Files.Count > 1)
                option = Loc.Format("Dialog_DeletePackageOptionFiles", preview.Files.Count, BytesToHumanReadableConverter.FormatBytes(preview.Size));
        }
        else if (items.Count == 1 && packages.Count == 0)
        {
            title = Loc.Get("Dialog_DeleteItemTitle");
            message = Loc.Format("Dialog_DeleteItemMessage", items.First().FileName);
            if (preview.Files.Count > 0)
                option = Loc.Format("Dialog_DeleteItemOptionFiles", BytesToHumanReadableConverter.FormatBytes(preview.Size));
        }
        else
        {
            title = Loc.Get("Dialog_DeleteMultipleTitle");
            message = Loc.Format("Dialog_DeleteMultipleMessage", count);
            if (preview.Files.Count > 0)
                option = Loc.Format("Dialog_DeleteMultipleOptionFiles", BytesToHumanReadableConverter.FormatBytes(preview.Size));
        }
        if (CleanupConfirmationOverride != null)
        {
            var response = CleanupConfirmationOverride(option);
            deleteFiles = response.DeleteFiles;
            recycleFiles = response.RecycleFiles;
            return response.Confirmed;
        }
        if (preview.Files.Count == 0)
        {
            recycleFiles = false;
            return Views.ConfirmDialog.ShowWithOption(title, message, option, out deleteFiles);
        }
        return Views.ConfirmDialog.ShowWithFileDeletionOptions(title, message, option, out deleteFiles, out recycleFiles);
    }

    private void RemoveSelectionFromUi(IReadOnlyCollection<DownloadPackage> packages, IReadOnlyCollection<DownloadItem> items)
    {
        var removedPackages = packages.ToList();
        foreach (var item in items)
        {
            var parent = Packages.FirstOrDefault(package => package.Items.Contains(item));
            if (parent == null)
                continue;
            parent.Items.Remove(item);
            if (parent.Items.Count == 0)
                removedPackages.Add(parent);
            else
                parent.RecalculateAggregates();
            if (SelectedItem == item)
                SelectedItem = null;
        }
        RemovePackagesFromUi(removedPackages);
        RecalculateGlobalStats();
        DownloadPersistenceService.Instance.RequestSave();
    }

    private void RemovePackagesFromUi(List<DownloadPackage> packages)
    {
        if (packages.Count == 0) return;

        // A released child may itself be part of the same removal.
        _isReorderingPackages = true;
        try
        {
            foreach (var package in packages)
                RemovePackageFromUi(package);
        }
        finally
        {
            _isReorderingPackages = false;
            RefreshRootPackages();
        }
    }

    private void RemovePackageFromUi(DownloadPackage package)
    {
        foreach (var child in package.ClippedPackages.ToList())
        {
            child.ParentPackageId = null;
            child.ParentPackageName = null;
            package.ClippedPackages.Remove(child);
        }
        if (package.ParentPackageId.HasValue)
        {
            Packages.FirstOrDefault(parent => parent.Id == package.ParentPackageId.Value)?.ClippedPackages.Remove(package);
            package.ParentPackageId = null;
            package.ParentPackageName = null;
        }
        if (SelectedItem != null && package.Items.Contains(SelectedItem))
            SelectedItem = null;
        Packages.Remove(package);
        if (SelectedPackage == package)
            SelectedPackage = null;
    }

    internal static bool HasSameCleanupSelectionPaths(IEnumerable<DownloadPackage> packages,
        IEnumerable<DownloadPackage> currentPackages, HashSet<Guid> packageIds, HashSet<Guid> itemIds)
    {
        var currentById = new Dictionary<Guid, DownloadPackage>();
        foreach (var package in currentPackages)
            currentById.TryAdd(package.Id, package);

        foreach (var package in packages)
        {
            bool wholePackage = packageIds.Contains(package.Id);
            if (!wholePackage && !package.Items.Any(item => itemIds.Contains(item.Id)))
                continue;

            if (!currentById.TryGetValue(package.Id, out var current) ||
                package.RequiresRecoveredPathConfirmation != current.RequiresRecoveredPathConfirmation ||
                !SamePath(package.SaveDirectory, current.SaveDirectory))
                return false;
            if (wholePackage && (!SamePath(package.Name, current.Name) ||
                !SamePath(package.ExtractionDirectory, current.ExtractionDirectory) ||
                !package.ExtractedFiles.SequenceEqual(current.ExtractedFiles) ||
                package.Items.Count != current.Items.Count))
                return false;

            var currentItemsById = new Dictionary<Guid, DownloadItem>();
            foreach (var item in current.Items)
                currentItemsById.TryAdd(item.Id, item);
            foreach (var item in package.Items)
                if ((wholePackage || itemIds.Contains(item.Id)) &&
                    (!currentItemsById.TryGetValue(item.Id, out var currentItem) ||
                     !SamePath(item.FileName, currentItem.FileName) || !SamePath(item.SaveFilePath, currentItem.SaveFilePath)))
                    return false;
        }
        return true;

        static bool SamePath(string? first, string? second) =>
            string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    }

    private sealed partial class CleanupSnapshot
    {
        internal List<DownloadPackage> Packages { get; }
        private readonly HashSet<Guid> _packageIds;
        private readonly HashSet<Guid> _itemIds;
        internal HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal long Size { get; private set; }
        internal bool HasEmptyPackageDirectory { get; private set; }

        internal CleanupSnapshot(List<DownloadPackage> packages, HashSet<Guid> packageIds, HashSet<Guid> itemIds)
        {
            Packages = packages;
            _packageIds = packageIds;
            _itemIds = itemIds;
        }

        internal void Scan()
        {
            var selectedPackages = Packages.Where(package => _packageIds.Contains(package.Id)).ToArray();
            foreach (var package in selectedPackages)
                package.RefreshAndCheckExistsOnDisk(persistChanges: false);

            var protectedPaths = GetProtectedCleanupPaths(Packages, _packageIds, _itemIds);
            foreach (var package in selectedPackages)
            {
                var files = GetOwnedPackageFiles(package).Where(path => !protectedPaths.Contains(path)).ToArray();
                Files.UnionWith(files);
                Directories.UnionWith(GetPackageCleanupDirectories(package, Packages, files));
            }
            foreach (var package in Packages)
            {
                if (_packageIds.Contains(package.Id)) continue;
                foreach (var item in package.Items.Where(item => _itemIds.Contains(item.Id)))
                    Files.UnionWith(GetItemFilesOnDisk(item, package.SaveDirectory).Where(path => !protectedPaths.Contains(path)));
            }
            HasEmptyPackageDirectory = Files.Count == 0 && Directories.Any(IsEmptyCleanupDirectory);
            Size = GetTotalFilesSizeOnDisk(Files);
        }

        internal bool StillOwnsDownloadFiles()
        {
            foreach (var package in Packages)
            foreach (var item in package.ItemsSnapshot)
            {
                if (!_packageIds.Contains(package.Id) && !_itemIds.Contains(item.Id)) continue;
                if (item.PartialFiles == null && item.PendingVerification == null && item.RejectedFiles == null) continue;
                string? target = GetItemCandidatePaths(item, package.SaveDirectory).FirstOrDefault();
                if (target == null) continue;
                foreach (string path in PackageImportTargets.ReservedPaths(target))
                    if (Files.Contains(path) && !item.CanManageDownloadFile(path, path[target.Length..])) return false;
            }
            return true;
        }

        internal bool HasSameSelectionPaths(CleanupSnapshot other) =>
            HasSameCleanupSelectionPaths(Packages, other.Packages, _packageIds, _itemIds);

        internal HashSet<Guid> GetConflictingOperationIds(IEnumerable<Guid> operationIds, IReadOnlyDictionary<Guid, Par2RepairService.RepairActivity>? repairs = null)
        {
            var ids = operationIds.ToHashSet();
            if (ids.Count == 0)
                return ids;
            try
            {
                var selected = Packages.Where(package => _packageIds.Contains(package.Id) ||
                    package.Items.Any(item => _itemIds.Contains(item.Id))).ToArray();
                var selectedDirectories = selected.SelectMany(GetPackageDirectories).ToArray();
                foreach (var id in ids.ToArray())
                {
                    var package = Packages.FirstOrDefault(candidate => candidate.Id == id);
                    if (package == null || selected.Any(candidate => candidate.Id == id))
                        continue;
                    var directories = GetPackageDirectories(package);
                    if (repairs != null && repairs.TryGetValue(id, out var repair))
                        directories = directories.Concat(repair.Directories);
                    var overlaps = directories.Any(directory => selectedDirectories.Any(selectedDirectory =>
                        IsWithinCleanupDirectory(directory, selectedDirectory) || IsWithinCleanupDirectory(selectedDirectory, directory)));
                    if (!overlaps)
                        ids.Remove(id);
                }
            }
            catch
            {
                return operationIds.ToHashSet();
            }
            return ids;
        }

        private static IEnumerable<string> GetPackageDirectories(DownloadPackage package)
        {
            if (!string.IsNullOrWhiteSpace(package.SaveDirectory))
                yield return package.SaveDirectory;
            if (!string.IsNullOrWhiteSpace(package.ExtractionDirectory))
                yield return package.ExtractionDirectory;
            foreach (var item in package.Items)
            {
                if (!string.IsNullOrWhiteSpace(item.SaveFilePath))
                {
                    var directory = Path.GetDirectoryName(item.SaveFilePath);
                    if (!string.IsNullOrWhiteSpace(directory))
                        yield return directory;
                }
            }
        }

        internal void Delete()
        {
            EnsureRecoveredPathsConfirmed();
            DeleteCleanupFiles(Files);
            RemoveEmptyCleanupDirectories(Directories);
        }
    }
}
