using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Reepax.Helpers;
using Reepax.Models;

namespace Reepax;

public partial class MainWindow
{
    private Point _itemDragStartPoint;
    private DownloadItem? _draggedItem;
    private DownloadItem? _pressedItem;
    private List<DownloadItem>? _draggedItems;
    private DownloadItem? _currentDropTargetItem;
    private bool _isDraggingItem;
    private bool _hasItemDragged;
    private bool _itemMouseDownWasSelected;
    private bool _itemMouseDownWasCtrl;

    private void SetItemDropTarget(DownloadItem? target, ItemDropAction action)
    {
        if (_currentDropTargetItem != null && _currentDropTargetItem != target)
        {
            if (_currentDropTargetItem.IsDropBefore) _currentDropTargetItem.IsDropBefore = false;
            if (_currentDropTargetItem.IsDropAfter) _currentDropTargetItem.IsDropAfter = false;
        }
        _currentDropTargetItem = target;
        if (target != null)
        {
            bool isBefore = (action == ItemDropAction.InsertBefore);
            bool isAfter = (action == ItemDropAction.InsertAfter);

            if (target.IsDropBefore != isBefore) target.IsDropBefore = isBefore;
            if (target.IsDropAfter != isAfter) target.IsDropAfter = isAfter;
        }
    }

    private void ClearAllDropTargets()
    {
        SetPackageDropTarget(null, PackageDropAction.None);
        SetItemDropTarget(null, ItemDropAction.None);

        if (_currentDropTargetPackage != null)
        {
            if (_currentDropTargetPackage.IsDropTarget) _currentDropTargetPackage.IsDropTarget = false;
            if (_currentDropTargetPackage.IsDropBefore) _currentDropTargetPackage.IsDropBefore = false;
            if (_currentDropTargetPackage.IsDropAfter) _currentDropTargetPackage.IsDropAfter = false;
            _currentDropTargetPackage = null;
        }

        if (_currentDropTargetItem != null)
        {
            if (_currentDropTargetItem.IsDropBefore) _currentDropTargetItem.IsDropBefore = false;
            if (_currentDropTargetItem.IsDropAfter) _currentDropTargetItem.IsDropAfter = false;
            _currentDropTargetItem = null;
        }
    }

    private void PackagesScrollViewer_DragOver(object sender, DragEventArgs e)
    {
        if (IsExternalDropData(e.Data))
        {
            ClearAllDropTargets();
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadItem"))
        {
            var sourceItem = _draggedItem ?? (e.Data.GetData("Reepax.DownloadItem") as DownloadItem);
            if (sourceItem != null)
            {
                // If cursor is within any element belonging to the sourceItem's package, keep Move cursor steady
                if (e.OriginalSource is DependencyObject dep)
                {
                    var curr = dep;
                    while (curr != null && curr != TreeListScrollViewer)
                    {
                        if (curr is FrameworkElement fe)
                        {
                            if (fe.DataContext is DownloadPackage dp && dp.Id == sourceItem.PackageId)
                            {
                                e.Effects = DragDropEffects.Move;
                                e.Handled = true;
                                return;
                            }
                            if (fe.DataContext is DownloadItem di && di.PackageId == sourceItem.PackageId)
                            {
                                e.Effects = DragDropEffects.Move;
                                e.Handled = true;
                                return;
                            }
                        }
                        curr = VisualTreeHelper.GetParent(curr);
                    }
                }
            }

            SetItemDropTarget(null, ItemDropAction.None);
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var pkg = _draggedPackage ?? (e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage);
            var pkgs = _draggedPackages ?? (e.Data.GetData("Reepax.DownloadPackageList") as List<DownloadPackage>);
            if (pkg != null && ViewModel?.RootPackages != null)
            {
                // If cursor is over any package row or child item element, keep Move cursor steady and let row handler handle it
                if (e.OriginalSource is DependencyObject dep)
                {
                    if (FindVisualParent<FrameworkElement>(dep) is FrameworkElement fe &&
                        (fe.DataContext is DownloadPackage || fe.DataContext is DownloadItem))
                    {
                        e.Effects = DragDropEffects.Move;
                        e.Handled = true;
                        return;
                    }
                }

                if (TryShowSiblingDrop(e, pkgs, null, PackageDropAction.InsertAfter)) return;

                // Highlight bottom of the last root package as drop target (drop at end)
                var lastPkg = ViewModel.RootPackages.LastOrDefault();
                if (lastPkg != null)
                {
                    if (lastPkg != pkg && (pkgs == null || !pkgs.Contains(lastPkg)))
                    {
                        SetPackageDropTarget(lastPkg, PackageDropAction.InsertAfter);
                    }
                    else
                    {
                        SetPackageDropTarget(null, PackageDropAction.None);
                    }
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                    return;
                }
            }
        }

        SetPackageDropTarget(null, PackageDropAction.None);
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void PackagesScrollViewer_DragLeave(object sender, DragEventArgs e)
    {
        if (TreeListScrollViewer == null) return;
        Point pt = e.GetPosition(TreeListScrollViewer);
        if (pt.X < 0 || pt.Y < 0 || pt.X > TreeListScrollViewer.ActualWidth || pt.Y > TreeListScrollViewer.ActualHeight)
        {
            ClearAllDropTargets();
        }
    }

    private void PackagesScrollViewer_Drop(object sender, DragEventArgs e)
    {
        if (IsExternalDropData(e.Data))
        {
            ProcessExternalDrop(e);
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var pkg = e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage;
            if (pkg != null)
            {
                var pkgs = e.Data.GetData("Reepax.DownloadPackageList") as List<DownloadPackage> ?? [pkg];
                e.Handled = true;
                ClearAllDropTargets();

                QueuePackageDrop(Dispatcher, ViewModel, pkg, pkgs);
                return;
            }
        }
        ClearAllDropTargets();
    }

    // =========================================================================
    // Item Drag & Drop Reordering
    // =========================================================================

    private void ItemRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressedItem = (sender as FrameworkElement)?.DataContext as DownloadItem;
        _itemMouseDownWasSelected = _pressedItem?.IsSelected == true;
        _itemMouseDownWasCtrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        _hasItemDragged = false;
        if (e.OriginalSource is DependencyObject source &&
            (FindVisualParent<ButtonBase>(source) != null || FindVisualParent<TextBox>(source) != null))
            _pressedItem = null;

        if ((_activeContextMenu != null && _activeContextMenu.IsOpen) ||
            (DateTime.UtcNow - _lastContextMenuClosedTime).TotalMilliseconds < 250)
        {
            if (_activeContextMenu != null && _activeContextMenu.IsOpen)
            {
                _activeContextMenu.IsOpen = false;
            }
            _activeContextMenu = null;
            _draggedItem = null;
            _isDraggingItem = false;
            ClearAllDropTargets();
            return;
        }

        if (e.OriginalSource is DependencyObject dep)
        {
            if (FindVisualParent<ButtonBase>(dep) != null || FindVisualParent<TextBox>(dep) != null)
            {
                _draggedItem = null;
                return;
            }
        }

        _itemDragStartPoint = e.GetPosition(this);
        _draggedItem = _pressedItem;
    }

    private void ItemRow_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedItem == null || _isDraggingItem)
            return;

        if ((_activeContextMenu != null && _activeContextMenu.IsOpen) ||
            (DateTime.UtcNow - _lastContextMenuClosedTime).TotalMilliseconds < 250)
        {
            _draggedItem = null;
            return;
        }

        Point currentPosition = e.GetPosition(this);
        if (DownloadListView.HasDragDistance(_itemDragStartPoint, currentPosition))
        {
            var itemToDrag = _draggedItem;
            _isDraggingItem = true;
            _hasItemDragged = true;
            try
            {
                var data = new DataObject();
                data.SetData("Reepax.DownloadItem", itemToDrag);

                var parentPkg = ViewModel.Packages.FirstOrDefault(p => p.Id == itemToDrag.PackageId);
                List<DownloadItem> itemsToDrag;
                if (itemToDrag.IsSelected && parentPkg != null)
                {
                    itemsToDrag = parentPkg.Items.Where(i => i.IsSelected).ToList();
                    if (!itemsToDrag.Contains(itemToDrag))
                    {
                        itemsToDrag.Add(itemToDrag);
                    }
                }
                else
                {
                    itemsToDrag = new List<DownloadItem> { itemToDrag };
                }

                _draggedItems = itemsToDrag;
                data.SetData("Reepax.DownloadItemList", itemsToDrag);

                ViewModel.IsDownloadDragInProgress = true;
                DragDrop.DoDragDrop(sender as DependencyObject ?? this, data, DragDropEffects.Move);
            }
            finally
            {
                DownloadRowsList.StopAutoScroll();
                ViewModel.IsDownloadDragInProgress = false;
                _isDraggingItem = false;
                _draggedItem = null;
                _draggedItems = null;
                ClearAllDropTargets();
            }
        }
    }

    private void ItemRow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressedItem != null)
            ViewModel.CompleteItemPointerSelection(_pressedItem, _itemMouseDownWasCtrl,
                _itemMouseDownWasSelected, _hasItemDragged);

        _pressedItem = null;
        _draggedItem = null;
        _draggedItems = null;
        _isDraggingItem = false;
        _hasItemDragged = false;
        ClearAllDropTargets();
    }

    internal static ItemDropAction CalculateItemDropAction(
        DownloadItem? sourceItem,
        DownloadItem? targetItem,
        double posY,
        double rowHeight)
    {
        if (sourceItem == null || targetItem == null || sourceItem == targetItem)
            return ItemDropAction.None;

        if (rowHeight <= 0) rowHeight = 26;

        return posY < rowHeight * 0.5
            ? ItemDropAction.InsertBefore
            : ItemDropAction.InsertAfter;
    }

    private void ItemRow_DragOver(object sender, DragEventArgs e)
    {
        if (IsExternalDropData(e.Data))
        {
            var targetElement = sender as FrameworkElement;
            var targetItem = targetElement?.DataContext as DownloadItem;
            var targetPkg = targetItem != null ? ViewModel?.Packages.FirstOrDefault(p => p.Id == targetItem.PackageId) : null;
            if (targetPkg != null)
            {
                SetPackageDropTarget(targetPkg, PackageDropAction.Clip);
            }
            else
            {
                ClearAllDropTargets();
            }
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadItem"))
        {
            var sourceItem = _draggedItem ?? (e.Data.GetData("Reepax.DownloadItem") as DownloadItem);
            var sourceItems = _draggedItems ?? (e.Data.GetData("Reepax.DownloadItemList") as List<DownloadItem>);
            var targetElement = sender as FrameworkElement;
            var targetItem = targetElement?.DataContext as DownloadItem;

            // Strict folder isolation: items can only be reordered within the exact same package!
            if (sourceItem != null && targetItem != null && targetElement != null)
            {
                if (sourceItem.PackageId == targetItem.PackageId)
                {
                    if (sourceItem == targetItem || (sourceItems != null && sourceItems.Contains(targetItem)))
                    {
                        // Hovering over self is a valid operation (no-op drop); keep Move cursor steady without flickering
                        SetItemDropTarget(null, ItemDropAction.None);
                        e.Effects = DragDropEffects.Move;
                        e.Handled = true;
                        return;
                    }

                    var pkg = ViewModel?.Packages?.FirstOrDefault(p => p.Id == targetItem.PackageId);
                    if (pkg != null)
                    {
                        int oldIdx = pkg.Items.IndexOf(sourceItem);
                        int targetIdx = pkg.Items.IndexOf(targetItem);
                        if (oldIdx >= 0 && targetIdx >= 0)
                        {
                            Point pos = e.GetPosition(targetElement);
                            double height = targetElement.ActualHeight;

                            var action = CalculateItemDropAction(sourceItem, targetItem, pos.Y, height);
                            int destIdx = action switch
                            {
                                ItemDropAction.InsertBefore => (oldIdx < targetIdx) ? targetIdx - 1 : targetIdx,
                                ItemDropAction.InsertAfter => (oldIdx < targetIdx) ? targetIdx : targetIdx + 1,
                                _ => oldIdx
                            };

                            if (destIdx == oldIdx)
                            {
                                // Dropping at current position is a no-op; suppress indicator but keep Move cursor steady without flickering
                                SetItemDropTarget(null, ItemDropAction.None);
                                e.Effects = DragDropEffects.Move;
                                e.Handled = true;
                                return;
                            }

                            if (action != ItemDropAction.None)
                            {
                                if (action == ItemDropAction.InsertAfter)
                                {
                                    // Canonical single line: if targetItem has a subsequent item in the package, show line at top of nextItem
                                    if (targetIdx < pkg.Items.Count - 1)
                                    {
                                        var nextItem = pkg.Items[targetIdx + 1];
                                        if (nextItem != sourceItem)
                                        {
                                            SetItemDropTarget(nextItem, ItemDropAction.InsertBefore);
                                            e.Effects = DragDropEffects.Move;
                                            e.Handled = true;
                                            return;
                                        }
                                    }
                                }

                                SetItemDropTarget(targetItem, action);
                                e.Effects = DragDropEffects.Move;
                                e.Handled = true;
                                return;
                            }
                        }
                    }
                }
            }

            SetItemDropTarget(null, ItemDropAction.None);
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var sourcePkg = _draggedPackage ?? (e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage);
            var sourcePkgs = _draggedPackages ?? (e.Data.GetData("Reepax.DownloadPackageList") as List<DownloadPackage>);
            var targetElement = sender as FrameworkElement;
            var targetItem = targetElement?.DataContext as DownloadItem;

            // Dragging a package over child items: seamlessly treat as inserting after the item's parent package
            if (sourcePkg != null && targetItem != null && ViewModel != null)
            {
                var parentPkg = ViewModel.Packages.FirstOrDefault(p => p.Id == targetItem.PackageId);
                if (parentPkg != null)
                {
                    if (parentPkg == sourcePkg || (sourcePkgs != null && sourcePkgs.Contains(parentPkg)))
                    {
                        // Dragging over own items: no-op drop, keep Move cursor steady without flickering
                        SetPackageDropTarget(null, PackageDropAction.None);
                        e.Effects = DragDropEffects.Move;
                        e.Handled = true;
                        return;
                    }

                    if (TryShowSiblingDrop(e, sourcePkgs, parentPkg, PackageDropAction.InsertAfter)) return;

                    var roots = ViewModel.RootPackages;
                    int oldIdx = roots.IndexOf(sourcePkg);
                    int parentIdx = roots.IndexOf(parentPkg);
                    if (oldIdx >= 0 && parentIdx >= 0)
                    {
                        int destIdx = (oldIdx < parentIdx) ? parentIdx : parentIdx + 1;
                        if (destIdx == oldIdx)
                        {
                            // Already immediately after parentPkg; no-op, keep Move cursor steady
                            SetPackageDropTarget(null, PackageDropAction.None);
                            e.Effects = DragDropEffects.Move;
                            e.Handled = true;
                            return;
                        }

                        if (parentIdx < roots.Count - 1)
                        {
                            var nextPkg = roots[parentIdx + 1];
                            if (nextPkg != sourcePkg)
                            {
                                SetPackageDropTarget(nextPkg, PackageDropAction.InsertBefore);
                                e.Effects = DragDropEffects.Move;
                                e.Handled = true;
                                return;
                            }
                        }

                        SetPackageDropTarget(parentPkg, PackageDropAction.InsertAfter);
                        e.Effects = DragDropEffects.Move;
                        e.Handled = true;
                        return;
                    }
                }
            }
        }

        SetItemDropTarget(null, ItemDropAction.None);
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void ItemRow_DragLeave(object sender, DragEventArgs e)
    {
        // Drop indicators are updated continuously in DragOver; no clearing on transient row leave
    }

    private void ItemRow_Drop(object sender, DragEventArgs e)
    {
        var targetElement = sender as FrameworkElement;
        var targetItem = targetElement?.DataContext as DownloadItem;
        var targetPkg = targetItem != null ? ViewModel?.Packages.FirstOrDefault(p => p.Id == targetItem.PackageId) : null;

        if (IsExternalDropData(e.Data))
        {
            ProcessExternalDrop(e, targetPkg);
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadItem"))
        {
            var sourceItem = e.Data.GetData("Reepax.DownloadItem") as DownloadItem;
            var sourceItems = (e.Data.GetData("Reepax.DownloadItemList") as List<DownloadItem>)
                              ?? (sourceItem != null ? new List<DownloadItem> { sourceItem } : null);

            // Strict folder isolation: only reordering within the same package is allowed
            if (sourceItem != null && targetItem != null && targetElement != null &&
                sourceItem != targetItem && sourceItem.PackageId == targetItem.PackageId &&
                (sourceItems == null || !sourceItems.Contains(targetItem)))
            {
                Point pos = e.GetPosition(targetElement);
                double height = targetElement.ActualHeight;

                var action = CalculateItemDropAction(sourceItem, targetItem, pos.Y, height);

                e.Handled = true;
                ClearAllDropTargets();

                // Dispatch collection mutations asynchronously to prevent COM OLE drag-drop deadlock
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    if (targetItem != null && ViewModel != null)
                    {
                        var items = sourceItems ?? new List<DownloadItem> { sourceItem };
                        if (action == ItemDropAction.InsertBefore)
                        {
                            ViewModel.MoveItemsBefore(items, targetItem);
                        }
                        else if (action == ItemDropAction.InsertAfter)
                        {
                            ViewModel.MoveItemsAfter(items, targetItem);
                        }
                    }
                });
                return;
            }
        }
        else if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var sourcePkg = e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage;
            if (sourcePkg != null && targetPkg != null && ViewModel is { } model)
            {
                e.Handled = true;
                ClearAllDropTargets();
                var sourcePkgs = e.Data.GetData("Reepax.DownloadPackageList") as List<DownloadPackage> ?? [sourcePkg];
                if (sourcePkg != targetPkg && !sourcePkgs.Contains(targetPkg))
                    QueuePackageDrop(Dispatcher, model, sourcePkg, sourcePkgs, targetPkg, PackageDropAction.InsertAfter);
                return;
            }
        }

        ClearAllDropTargets();
    }
}
