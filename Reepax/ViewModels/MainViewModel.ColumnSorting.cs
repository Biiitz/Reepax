using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Models;
using Reepax.Services.Storage;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    // =========================================================================
    // Column Sorting
    // =========================================================================

    [ObservableProperty]
    private string? _sortColumn;

    [ObservableProperty]
    private ListSortDirection? _sortDirection;

    public static bool IsDefaultSortDescending(string column) => column switch
    {
        "Size" => true,          // 1st click: larger
        "Speed" => true,         // 1st click: faster
        "Progress" => true,      // 1st click: higher %
        "AddedDate" => true,     // 1st click: newer
        "CompletedDate" => true, // 1st click: newer
        "Status" => true,        // 1st click: active downloads first
        "Duration" => true,      // 1st click: longest first
        "Actions" => true,       // 1st click: packages with most items first
        _ => false               // Name, Hoster, SavePath, Checksum, Eta: 1st click Ascending
    };

    public void ToggleColumnSort(string column)
    {
        if (string.IsNullOrEmpty(column)) return;

        if (!string.Equals(SortColumn, column, StringComparison.OrdinalIgnoreCase))
        {
            // 1st click on a new column: activate default sort
            SortColumn = column;
            SortDirection = IsDefaultSortDescending(column)
                ? ListSortDirection.Descending
                : ListSortDirection.Ascending;
        }
        else
        {
            // Clicking on the SAME column: cycle: State 1 -> State 2 -> State 3 (Off)
            bool defaultDesc = IsDefaultSortDescending(column);
            var firstDir = defaultDesc ? ListSortDirection.Descending : ListSortDirection.Ascending;
            var secondDir = defaultDesc ? ListSortDirection.Ascending : ListSortDirection.Descending;

            if (SortDirection == firstDir)
            {
                SortDirection = secondDir;
            }
            else
            {
                SortColumn = null;
                SortDirection = null;
            }
        }

        ApplyCurrentSort();
    }

    private bool CanResetPackageSorting(DownloadPackage? package)
    {
        if (package == null || SelectedMainTab != AppMainTab.Downloads || IsBusy || IsRemovalInProgress)
            return false;

        var packages = GetPackagesForContextAction(package);
        return packages.Length > 0 && packages.All(entry => !entry.IsEditing &&
            entry.ItemsSnapshot.All(item => !item.IsUnavailableForProcessing)) &&
            packages.Any(HasResettableItemOrder);
    }

    private bool HasResettableItemOrder(DownloadPackage package)
    {
        var addedOrder = package.Items.OrderBy(item => item.AddedOrderIndex).ToArray();
        return !package.Items.SequenceEqual(addedOrder) ||
            (!string.IsNullOrEmpty(SortColumn) && SortDirection.HasValue &&
             !package.Items.OrderBy(item => item.OriginalOrderIndex).ThenBy(item => item.CreatedAt).SequenceEqual(addedOrder));
    }

    [RelayCommand(CanExecute = nameof(CanResetPackageSorting))]
    private void ResetPackageSorting(DownloadPackage? package)
    {
        if (!CanResetPackageSorting(package)) return;

        // Clear the global sort without rearranging unrelated packages.
        SortColumn = null;
        SortDirection = null;
        foreach (var entry in GetPackagesForContextAction(package!))
        {
            SyncItemOrder(entry, entry.Items.OrderBy(item => item.AddedOrderIndex).ToArray());
            for (int index = 0; index < entry.Items.Count; index++)
                entry.Items[index].OriginalOrderIndex = index + 1;
        }

        DownloadPersistenceService.Instance.RequestSave();
        ResetPackageSortingCommand.NotifyCanExecuteChanged();
    }

    public void ClearColumnSort()
    {
        if (SortColumn != null || SortDirection != null)
        {
            SortColumn = null;
            SortDirection = null;
            ApplyCurrentSort();
        }
    }

    private static void EnsureOriginalItemOrder(DownloadPackage package)
    {
        int last = 0;
        foreach (var item in package.Items)
        {
            if (item.OriginalOrderIndex == 0)
                item.OriginalOrderIndex = ++last;
            else
                last = Math.Max(last, item.OriginalOrderIndex);
        }
    }

    private void SortChangedItemLists(IEnumerable<DownloadPackage> packages)
    {
        if (string.IsNullOrEmpty(SortColumn) || SortDirection is not { } direction)
            return;

        string column = SortColumn;
        string property = column switch
        {
            "Name" or "Actions" => nameof(DownloadItem.FileName),
            "Hoster" => nameof(DownloadItem.HosterName),
            "SavePath" => nameof(DownloadItem.SaveFilePath),
            "Size" => nameof(DownloadItem.TotalBytes),
            "Progress" => nameof(DownloadItem.ProgressPercentage),
            "Speed" => nameof(DownloadItem.SpeedBytesPerSecond),
            "Eta" => nameof(DownloadItem.RemainingSeconds),
            "Status" => nameof(DownloadItem.Status),
            "Duration" => nameof(DownloadItem.Duration),
            "AddedDate" => nameof(DownloadItem.CreatedAt),
            "CompletedDate" => nameof(DownloadItem.CompletedAt),
            "Checksum" => nameof(DownloadItem.DisplayChecksum),
            _ => column
        };
        foreach (var package in packages)
        {
            if (package.SortedItemDirection == direction && package.ItemSortProperty == property)
                continue;

            EnsureOriginalItemOrder(package);
            package.SortedItemDirection = null;
            package.ItemSortProperty = property;
            SyncItemOrder(package, SortItems(package.Items.ToList(), column, direction));
            // A running clock advances even without a property notification.
            if (column != "Duration" || !package.Items.Any(item => item.IsTransferActive))
                package.SortedItemDirection = direction;
        }
    }

    public void ApplyCurrentSort()
    {
        if (string.IsNullOrEmpty(SortColumn) || !SortDirection.HasValue)
        {
            // Restore natural queue order
            var naturalRoots = Packages.Where(p => !p.IsClipped && MatchesFilter(p)).ToList();
            SyncOrder(RootPackages, naturalRoots);
            var children = Packages.Where(p => p.IsClipped).ToLookup(p => p.ParentPackageId);

            foreach (var pkg in Packages)
            {
                EnsureOriginalItemOrder(pkg);
                var naturalItems = pkg.Items.OrderBy(i => i.OriginalOrderIndex).ThenBy(i => i.CreatedAt).ToList();
                SyncItemOrder(pkg, naturalItems);
                if (pkg.ClippedPackages.Count > 1)
                {
                    var naturalClipped = children[pkg.Id].ToList();
                    SyncOrder(pkg.ClippedPackages, naturalClipped);
                }
            }
            return;
        }

        string col = SortColumn;
        ListSortDirection dir = SortDirection.Value;

        // Hoster and checksum use the first file as the package key.
        SortChangedItemLists(Packages);
        var sortedRoots = SortPackages(RootPackages.ToList(), col, dir);
        SyncOrder(RootPackages, sortedRoots);

        foreach (var pkg in Packages)
        {
            if (pkg.ClippedPackages.Count > 1)
            {
                var sortedClipped = SortPackages(pkg.ClippedPackages.ToList(), col, dir);
                SyncOrder(pkg.ClippedPackages, sortedClipped);
            }
        }
    }

    public static List<DownloadPackage> SortPackages(List<DownloadPackage> list, string column, ListSortDirection direction)
    {
        bool asc = direction == ListSortDirection.Ascending;
        return column switch
        {
            "Name" => asc
                ? list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList(),

            "Hoster" => asc
                ? list.OrderBy(p => p.Items.FirstOrDefault()?.HosterName ?? "", StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(p => p.Items.FirstOrDefault()?.HosterName ?? "", StringComparer.OrdinalIgnoreCase).ToList(),

            "SavePath" => asc
                ? list.OrderBy(p => p.SaveDirectory, StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(p => p.SaveDirectory, StringComparer.OrdinalIgnoreCase).ToList(),

            "Size" => asc
                ? list.OrderBy(p => p.TotalBytes).ToList()
                : list.OrderByDescending(p => p.TotalBytes).ToList(),

            "Progress" => asc
                ? list.OrderBy(p => p.ProgressPercentage).ToList()
                : list.OrderByDescending(p => p.ProgressPercentage).ToList(),

            "Speed" => asc
                ? list.OrderBy(p => p.SpeedBytesPerSecond).ToList()
                : list.OrderByDescending(p => p.SpeedBytesPerSecond).ToList(),

            "Eta" => asc
                ? list.OrderBy(p => p.RemainingSeconds <= 0 ? double.MaxValue : p.RemainingSeconds).ToList()
                : list.OrderByDescending(p => p.RemainingSeconds).ToList(),

            "Status" => asc
                ? list.OrderBy(p => GetStatusSortRank(p.PackageStatus)).ToList()
                : list.OrderByDescending(p => GetStatusSortRank(p.PackageStatus)).ToList(),

            "Duration" => asc
                ? list.OrderBy(p => p.Duration).ToList()
                : list.OrderByDescending(p => p.Duration).ToList(),

            "AddedDate" => asc
                ? list.OrderBy(p => p.CreatedAt).ToList()
                : list.OrderByDescending(p => p.CreatedAt).ToList(),

            "CompletedDate" => asc
                ? list.OrderBy(p => p.PackageCompletedAt ?? DateTime.MinValue).ToList()
                : list.OrderByDescending(p => p.PackageCompletedAt ?? DateTime.MinValue).ToList(),

            "Checksum" => asc
                ? list.OrderBy(p => p.Items.FirstOrDefault()?.DisplayChecksum ?? "", StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(p => p.Items.FirstOrDefault()?.DisplayChecksum ?? "", StringComparer.OrdinalIgnoreCase).ToList(),

            "Actions" => asc
                ? list.OrderBy(p => p.Items.Count).ToList()
                : list.OrderByDescending(p => p.Items.Count).ToList(),

            _ => list
        };
    }

    public static List<DownloadItem> SortItems(List<DownloadItem> list, string column, ListSortDirection direction)
    {
        bool asc = direction == ListSortDirection.Ascending;
        return column switch
        {
            "Name" => asc
                ? list.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),

            "Hoster" => asc
                ? list.OrderBy(i => i.HosterName, StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(i => i.HosterName, StringComparer.OrdinalIgnoreCase).ToList(),

            "SavePath" => asc
                ? list.OrderBy(i => i.SaveFilePath ?? "", StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(i => i.SaveFilePath ?? "", StringComparer.OrdinalIgnoreCase).ToList(),

            "Size" => asc
                ? list.OrderBy(i => i.TotalBytes).ToList()
                : list.OrderByDescending(i => i.TotalBytes).ToList(),

            "Progress" => asc
                ? list.OrderBy(i => i.ProgressPercentage).ToList()
                : list.OrderByDescending(i => i.ProgressPercentage).ToList(),

            "Speed" => asc
                ? list.OrderBy(i => i.SpeedBytesPerSecond).ToList()
                : list.OrderByDescending(i => i.SpeedBytesPerSecond).ToList(),

            "Eta" => asc
                ? list.OrderBy(i => i.RemainingSeconds <= 0 ? double.MaxValue : i.RemainingSeconds).ToList()
                : list.OrderByDescending(i => i.RemainingSeconds).ToList(),

            "Status" => asc
                ? list.OrderBy(i => GetStatusSortRank(i.Status)).ToList()
                : list.OrderByDescending(i => GetStatusSortRank(i.Status)).ToList(),

            "Duration" => asc
                ? list.OrderBy(i => i.Duration).ToList()
                : list.OrderByDescending(i => i.Duration).ToList(),

            "AddedDate" => asc
                ? list.OrderBy(i => i.CreatedAt).ToList()
                : list.OrderByDescending(i => i.CreatedAt).ToList(),

            "CompletedDate" => asc
                ? list.OrderBy(i => i.CompletedAt ?? DateTime.MinValue).ToList()
                : list.OrderByDescending(i => i.CompletedAt ?? DateTime.MinValue).ToList(),

            "Checksum" => asc
                ? list.OrderBy(i => i.DisplayChecksum ?? "", StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(i => i.DisplayChecksum ?? "", StringComparer.OrdinalIgnoreCase).ToList(),

            "Actions" => asc
                ? list.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList()
                : list.OrderByDescending(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),

            _ => list
        };
    }

    private static int GetStatusSortRank(DownloadStatus status) => status switch
    {
        DownloadStatus.Downloading => 10,
        DownloadStatus.SolvingCaptcha => 9,
        DownloadStatus.WaitingForBrowser => 8,
        DownloadStatus.InBrowser => 7,
        DownloadStatus.Queued => 6,
        DownloadStatus.Paused => 5,
        DownloadStatus.Completed => 2,
        DownloadStatus.Failed => 1,
        DownloadStatus.Aborted => 0,
        _ => 0
    };

    private static void SyncItemOrder(DownloadPackage package, IList<DownloadItem> targetOrder)
    {
        if (package.Items.SequenceEqual(targetOrder)) return;
        package.UpdateItems(() => SyncOrder(package.Items, targetOrder));
    }

    public static void SyncOrder<T>(ObservableCollection<T> collection, IList<T> targetOrder)
    {
        for (int targetIndex = 0; targetIndex < targetOrder.Count; targetIndex++)
        {
            if (targetIndex < collection.Count &&
                EqualityComparer<T>.Default.Equals(collection[targetIndex], targetOrder[targetIndex]))
                continue;
            int currentIndex = collection.IndexOf(targetOrder[targetIndex]);
            if (currentIndex >= 0 && targetIndex < collection.Count && currentIndex != targetIndex)
            {
                collection.Move(currentIndex, targetIndex);
            }
        }
    }
}
