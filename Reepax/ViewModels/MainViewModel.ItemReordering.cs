using System.Windows;
using Reepax.Models;
using Reepax.Services.Storage;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    /// <summary>
    /// Moves a download item immediately before the target item within the same package.
    /// </summary>
    public void MoveItemBefore(DownloadItem itemToMove, DownloadItem targetItem)
    {
        if (itemToMove == null || targetItem == null || itemToMove == targetItem)
            return;

        var sourcePkg = Packages.FirstOrDefault(p => p.Id == itemToMove.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(itemToMove));
        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));

        // Strict folder isolation: moving items between different packages is disallowed
        if (sourcePkg == null || targetPkg == null || sourcePkg != targetPkg)
            return;

        // Reset column sorting if active so manual order is visible
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        int oldIdx = sourcePkg.Items.IndexOf(itemToMove);
        int targetIdx = sourcePkg.Items.IndexOf(targetItem);
        if (oldIdx < 0 || targetIdx < 0 || oldIdx == targetIdx)
            return;

        int newIdx = oldIdx < targetIdx ? targetIdx - 1 : targetIdx;
        if (newIdx != oldIdx)
        {
            sourcePkg.Items.Move(oldIdx, newIdx);
            for (int i = 0; i < sourcePkg.Items.Count; i++)
            {
                sourcePkg.Items[i].OriginalOrderIndex = i + 1;
            }

            DownloadPersistenceService.Instance.RequestSave();
            TriggerItemMoveAnimation(itemToMove, movedUp: newIdx < oldIdx);
        }
    }

    /// <summary>
    /// Moves a download item immediately after the target item within the same package.
    /// Cross-package reordering is disallowed to preserve folder integrity.
    /// </summary>
    public void MoveItemAfter(DownloadItem itemToMove, DownloadItem targetItem)
    {
        if (itemToMove == null || targetItem == null || itemToMove == targetItem)
            return;

        var sourcePkg = Packages.FirstOrDefault(p => p.Id == itemToMove.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(itemToMove));
        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));

        // Strict folder isolation: moving items between different packages is disallowed
        if (sourcePkg == null || targetPkg == null || sourcePkg != targetPkg)
            return;

        // Reset column sorting if active so manual order is visible
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        int oldIdx = sourcePkg.Items.IndexOf(itemToMove);
        int targetIdx = sourcePkg.Items.IndexOf(targetItem);
        if (oldIdx < 0 || targetIdx < 0 || oldIdx == targetIdx)
            return;

        int newIdx = oldIdx < targetIdx ? targetIdx : targetIdx + 1;
        if (newIdx > sourcePkg.Items.Count - 1) newIdx = sourcePkg.Items.Count - 1;

        if (newIdx != oldIdx)
        {
            sourcePkg.Items.Move(oldIdx, newIdx);
            for (int i = 0; i < sourcePkg.Items.Count; i++)
            {
                sourcePkg.Items[i].OriginalOrderIndex = i + 1;
            }

            DownloadPersistenceService.Instance.RequestSave();
            TriggerItemMoveAnimation(itemToMove, movedUp: newIdx < oldIdx);
        }
    }

    /// <summary>
    /// Moves multiple download items immediately before the specified target item within the same package.
    /// Preserves the relative order of the moved items.
    /// </summary>
    public void MoveItemsBefore(IList<DownloadItem> itemsToMove, DownloadItem targetItem)
    {
        if (itemsToMove == null || itemsToMove.Count == 0 || targetItem == null)
            return;

        if (itemsToMove.Count == 1)
        {
            MoveItemBefore(itemsToMove[0], targetItem);
            return;
        }

        if (itemsToMove.Contains(targetItem))
            return;

        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));
        if (targetPkg == null)
            return;

        var validItems = itemsToMove.Where(i => i != null && i.PackageId == targetPkg.Id && targetPkg.Items.Contains(i)).ToList();
        if (validItems.Count == 0)
            return;

        validItems = validItems.OrderBy(i => targetPkg.Items.IndexOf(i)).ToList();
        foreach (var item in validItems)
        {
            MoveItemBefore(item, targetItem);
        }
    }

    /// <summary>
    /// Moves multiple download items immediately after the specified target item within the same package.
    /// Preserves the relative order of the moved items.
    /// </summary>
    public void MoveItemsAfter(IList<DownloadItem> itemsToMove, DownloadItem targetItem)
    {
        if (itemsToMove == null || itemsToMove.Count == 0 || targetItem == null)
            return;

        if (itemsToMove.Count == 1)
        {
            MoveItemAfter(itemsToMove[0], targetItem);
            return;
        }

        if (itemsToMove.Contains(targetItem))
            return;

        var targetPkg = Packages.FirstOrDefault(p => p.Id == targetItem.PackageId)
                        ?? Packages.FirstOrDefault(p => p.Items.Contains(targetItem));
        if (targetPkg == null)
            return;

        var validItems = itemsToMove.Where(i => i != null && i.PackageId == targetPkg.Id && targetPkg.Items.Contains(i)).ToList();
        if (validItems.Count == 0)
            return;

        validItems = validItems.OrderBy(i => targetPkg.Items.IndexOf(i)).ToList();
        for (int i = validItems.Count - 1; i >= 0; i--)
        {
            MoveItemAfter(validItems[i], targetItem);
        }
    }

    /// <summary>
    /// Cross-package item moving is disallowed to preserve folder isolation.
    /// </summary>
    public void MoveItemToPackage(DownloadItem itemToMove, DownloadPackage targetPackage)
    {
        // Moving items between packages is disallowed
        return;
    }

    public void TriggerItemMoveAnimation(DownloadItem item, bool movedUp = true)
    {
        if (item == null) return;
        item.IsJustMoved = false;
        item.IsJustMovedUp = false;
        item.IsJustMovedDown = false;

        var app = Application.Current;
        if (!DownloadPersistenceService.IsTestEnvironment && app?.Dispatcher != null &&
            app.Dispatcher.Thread?.IsAlive == true &&
            !app.Dispatcher.HasShutdownStarted &&
            !app.Dispatcher.HasShutdownFinished)
        {
            app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                item.IsJustMoved = true;
                if (movedUp)
                {
                    item.IsJustMovedUp = true;
                }
                else
                {
                    item.IsJustMovedDown = true;
                }

                _ = Task.Delay(200).ContinueWith(_ =>
                {
                    SafeDispatch(() =>
                    {
                        item.IsJustMoved = false;
                        item.IsJustMovedUp = false;
                        item.IsJustMovedDown = false;
                    });
                });
            });
        }
        else
        {
            item.IsJustMoved = true;
            if (movedUp) item.IsJustMovedUp = true;
            else item.IsJustMovedDown = true;
            if (DownloadPersistenceService.IsTestEnvironment)
            {
                item.IsJustMoved = false;
                item.IsJustMovedUp = false;
                item.IsJustMovedDown = false;
            }
        }
    }
}
