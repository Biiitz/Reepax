using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.ViewModels;

namespace Reepax;

public partial class MainWindow
{
    private Point _dragStartPoint;
    private DownloadPackage? _draggedPackage;
    private DownloadPackage? _pressedPackage;
    private List<DownloadPackage>? _draggedPackages;
    private DownloadPackage? _currentDropTargetPackage;
    private bool _isDraggingPackage;
    private bool _hasPackageDragged;
    private bool _packageMouseDownWasSelected;
    private bool _packageMouseDownWasCtrl;

    private void SetPackageDropTarget(DownloadPackage? target, PackageDropAction action)
    {
        if (_currentDropTargetPackage != null && _currentDropTargetPackage != target)
        {
            if (_currentDropTargetPackage.IsDropTarget) _currentDropTargetPackage.IsDropTarget = false;
            if (_currentDropTargetPackage.IsDropBefore) _currentDropTargetPackage.IsDropBefore = false;
            if (_currentDropTargetPackage.IsDropAfter) _currentDropTargetPackage.IsDropAfter = false;
        }
        _currentDropTargetPackage = target;
        if (target != null)
        {
            bool isClip = (action == PackageDropAction.Clip);
            bool isBefore = (action == PackageDropAction.InsertBefore);
            bool isAfter = (action == PackageDropAction.InsertAfter);

            if (target.IsDropTarget != isClip) target.IsDropTarget = isClip;
            if (target.IsDropBefore != isBefore) target.IsDropBefore = isBefore;
            if (target.IsDropAfter != isAfter) target.IsDropAfter = isAfter;
        }
    }

    private bool TryShowSiblingDrop(DragEventArgs e, List<DownloadPackage>? group,
        DownloadPackage? target, PackageDropAction action)
    {
        if (group is not { Count: > 1 } || action == PackageDropAction.Clip || !group.Any(p => p.IsClipped))
            return false;

        var parent = ViewModel.GetSiblingMoveParent(group, target);
        var anchor = target ?? parent?.ClippedPackages.LastOrDefault();
        if (parent == null || anchor == null)
        {
            SetPackageDropTarget(null, PackageDropAction.None);
            e.Effects = DragDropEffects.None;
        }
        else
        {
            var siblings = parent.ClippedPackages;
            int boundary = siblings.IndexOf(anchor) + (action == PackageDropAction.InsertAfter ? 1 : 0);
            int start = action == PackageDropAction.InsertBefore ? boundary - group.Count : boundary;
            if (target == null) start = siblings.Count - group.Count;
            bool unchanged = start >= 0 && start + group.Count <= siblings.Count &&
                siblings.Skip(start).Take(group.Count).All(group.Contains);
            if (unchanged)
                SetPackageDropTarget(null, PackageDropAction.None);
            else
                SetPackageDropTarget(anchor, action);
            e.Effects = DragDropEffects.Move;
        }
        e.Handled = true;
        return true;
    }

    private void PackageRow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressedPackage = (sender as FrameworkElement)?.DataContext as DownloadPackage;
        _packageMouseDownWasSelected = _pressedPackage?.IsSelected == true;
        _packageMouseDownWasCtrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        _hasPackageDragged = false;
        if (e.OriginalSource is DependencyObject source &&
            (FindVisualParent<ButtonBase>(source) != null || FindVisualParent<TextBox>(source) != null))
            _pressedPackage = null;

        // If a context menu is still open or was just closed (within 250ms),
        // this click must never initiate a drag operation.
        if ((_activeContextMenu != null && _activeContextMenu.IsOpen) ||
            (DateTime.UtcNow - _lastContextMenuClosedTime).TotalMilliseconds < 250)
        {
            if (_activeContextMenu != null && _activeContextMenu.IsOpen)
            {
                _activeContextMenu.IsOpen = false;
            }
            _activeContextMenu = null;
            _draggedPackage = null;
            _isDraggingPackage = false;
            ClearAllDropTargets();
            return;
        }

        if (e.OriginalSource is DependencyObject dep)
        {
            // Do not initiate drag if user is clicking interactive controls (Buttons, TextBoxes, ToggleButtons)
            if (FindVisualParent<ButtonBase>(dep) != null || FindVisualParent<TextBox>(dep) != null)
            {
                _draggedPackage = null;
                return;
            }
        }

        _dragStartPoint = e.GetPosition(this);
        _draggedPackage = _pressedPackage;
    }

    private void PackageRow_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedPackage == null || _isDraggingPackage)
            return;

        if ((_activeContextMenu != null && _activeContextMenu.IsOpen) ||
            (DateTime.UtcNow - _lastContextMenuClosedTime).TotalMilliseconds < 250)
        {
            _draggedPackage = null;
            return;
        }

        Point currentPosition = e.GetPosition(this);
        if (DownloadListView.HasDragDistance(_dragStartPoint, currentPosition))
        {
            var pkgToDrag = _draggedPackage;
            var pkgsToDrag = GetPackageDragSelection(ViewModel, pkgToDrag);
            if (pkgsToDrag.Count == 0) return;

            _isDraggingPackage = true;
            _hasPackageDragged = true;
            try
            {
                var data = new DataObject();
                data.SetData("Reepax.DownloadPackage", pkgToDrag);

                _draggedPackages = pkgsToDrag;
                data.SetData("Reepax.DownloadPackageList", pkgsToDrag);

                ViewModel.IsDownloadDragInProgress = true;
                DragDrop.DoDragDrop(sender as DependencyObject ?? this, data, DragDropEffects.Move);
            }
            finally
            {
                DownloadRowsList.StopAutoScroll();
                ViewModel.IsDownloadDragInProgress = false;
                _isDraggingPackage = false;
                _draggedPackage = null;
                _draggedPackages = null;
                ClearAllDropTargets();
            }
        }
    }

    internal static List<DownloadPackage> GetPackageDragSelection(MainViewModel model, DownloadPackage source)
    {
        var visible = GetVisiblePackageDragRows(model);
        if (!visible.Contains(source)) return [];
        if (!source.IsSelected) return [source];

        return model.Packages.Where(package => package.IsSelected && visible.Contains(package)).ToList();
    }

    private static HashSet<DownloadPackage> GetVisiblePackageDragRows(MainViewModel model)
    {
        // Status changes can leave the displayed roots stale until the drag ends.
        var visible = DownloadListProjection.EnumeratePackages(model.RootPackages.Where(model.MatchesFilter)).ToHashSet();
        visible.IntersectWith(model.Packages);
        return visible;
    }

    private void PackageRow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pressedPackage != null)
            ViewModel.CompletePackagePointerSelection(_pressedPackage, _packageMouseDownWasCtrl,
                _packageMouseDownWasSelected, _hasPackageDragged);

        _pressedPackage = null;
        _draggedPackage = null;
        _draggedPackages = null;
        _isDraggingPackage = false;
        _hasPackageDragged = false;
        ClearAllDropTargets();
    }

    internal static PackageDropAction CalculatePackageDropAction(
        DownloadPackage? sourcePkg,
        DownloadPackage? targetPkg,
        double posY,
        double rowHeight)
    {
        if (sourcePkg == null || targetPkg == null || sourcePkg == targetPkg)
            return PackageDropAction.None;

        if (rowHeight <= 0) rowHeight = 30;

        bool canClip = MainViewModel.CanClip(sourcePkg, targetPkg);

        if (canClip)
        {
            // If cursor is near top edge (upper 28%), drop before
            if (posY < rowHeight * 0.28)
                return PackageDropAction.InsertBefore;

            // If cursor is near bottom edge (lower 28%), drop after
            if (posY > rowHeight * 0.72)
                return PackageDropAction.InsertAfter;

            // Center 44% zone: clip/combine into target package
            return PackageDropAction.Clip;
        }
        else
        {
            // When clipping is not allowed, split top/bottom 50/50 for smooth reordering
            return posY < rowHeight * 0.5
                ? PackageDropAction.InsertBefore
                : PackageDropAction.InsertAfter;
        }
    }

    private void PackageRow_DragOver(object sender, DragEventArgs e)
    {
        if (IsExternalDropData(e.Data))
        {
            var targetElement = sender as FrameworkElement;
            var targetPkg = targetElement?.DataContext as DownloadPackage;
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
            var targetElement = sender as FrameworkElement;
            var targetPkg = targetElement?.DataContext as DownloadPackage;

            // If hovering over the package that owns this item (e.g. its header), keep Move cursor steady without drop target
            if (sourceItem != null && targetPkg != null && targetPkg.Id == sourceItem.PackageId)
            {
                SetItemDropTarget(null, ItemDropAction.None);
                SetPackageDropTarget(null, PackageDropAction.None);
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
                return;
            }

            // Moving items between different packages is strictly disallowed
            SetItemDropTarget(null, ItemDropAction.None);
            SetPackageDropTarget(null, PackageDropAction.None);
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var sourcePkg = _draggedPackage ?? (e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage);
            var sourcePkgs = _draggedPackages ?? (e.Data.GetData("Reepax.DownloadPackageList") as List<DownloadPackage>);
            var targetElement = sender as FrameworkElement;
            var targetPkg = targetElement?.DataContext as DownloadPackage;

            if (sourcePkg != null && targetPkg != null && targetElement != null)
            {
                if (sourcePkg == targetPkg || (sourcePkgs != null && sourcePkgs.Contains(targetPkg)))
                {
                    // Dragging over self is a valid operation (no-op drop); keep Move cursor steady without flickering
                    SetPackageDropTarget(null, PackageDropAction.None);
                    e.Effects = DragDropEffects.Move;
                    e.Handled = true;
                    return;
                }

                Point pos = e.GetPosition(targetElement);
                double height = targetElement.ActualHeight;

                var action = CalculatePackageDropAction(sourcePkg, targetPkg, pos.Y, height);

                if (action != PackageDropAction.None)
                {
                    if (TryShowSiblingDrop(e, sourcePkgs, targetPkg, action)) return;

                    // Check for intra-parent clipped package reordering
                    if (sourcePkg.ParentPackageId.HasValue && targetPkg.ParentPackageId.HasValue &&
                        sourcePkg.ParentPackageId.Value == targetPkg.ParentPackageId.Value)
                    {
                        var parent = ViewModel?.Packages.FirstOrDefault(p => p.Id == sourcePkg.ParentPackageId.Value);
                        if (parent != null)
                        {
                            int oldCIdx = parent.ClippedPackages.IndexOf(sourcePkg);
                            int targetCIdx = parent.ClippedPackages.IndexOf(targetPkg);

                            if (oldCIdx >= 0 && targetCIdx >= 0)
                            {
                                int destCIdx = action switch
                                {
                                    PackageDropAction.InsertBefore => (oldCIdx < targetCIdx) ? targetCIdx - 1 : targetCIdx,
                                    PackageDropAction.InsertAfter => (oldCIdx < targetCIdx) ? targetCIdx : targetCIdx + 1,
                                    _ => oldCIdx
                                };

                                if (destCIdx == oldCIdx)
                                {
                                    SetPackageDropTarget(null, PackageDropAction.None);
                                    e.Effects = DragDropEffects.Move;
                                    e.Handled = true;
                                    return;
                                }

                                if (action == PackageDropAction.InsertAfter && targetCIdx >= 0 && targetCIdx < parent.ClippedPackages.Count - 1)
                                {
                                    var nextClipped = parent.ClippedPackages[targetCIdx + 1];
                                    if (nextClipped != sourcePkg)
                                    {
                                        SetPackageDropTarget(nextClipped, PackageDropAction.InsertBefore);
                                        e.Effects = DragDropEffects.Move;
                                        e.Handled = true;
                                        return;
                                    }
                                }
                            }
                        }
                    }

                    var roots = ViewModel?.RootPackages;
                    if (roots != null)
                    {
                        int oldIdx = roots.IndexOf(sourcePkg);
                        int targetIdx = roots.IndexOf(targetPkg);

                        if (action != PackageDropAction.Clip && oldIdx >= 0 && targetIdx >= 0)
                        {
                            int destIdx = action switch
                            {
                                PackageDropAction.InsertBefore => (oldIdx < targetIdx) ? targetIdx - 1 : targetIdx,
                                PackageDropAction.InsertAfter => (oldIdx < targetIdx) ? targetIdx : targetIdx + 1,
                                _ => oldIdx
                            };

                            if (destIdx == oldIdx)
                            {
                                // Dropping at current position is a no-op; suppress indicator but keep Move cursor steady
                                SetPackageDropTarget(null, PackageDropAction.None);
                                e.Effects = DragDropEffects.Move;
                                e.Handled = true;
                                return;
                            }
                        }

                        if (action == PackageDropAction.InsertAfter)
                        {
                            // Canonical single line: if targetPkg has a subsequent package, show line at top of next package
                            if (targetIdx >= 0 && targetIdx < roots.Count - 1)
                            {
                                var nextPkg = roots[targetIdx + 1];
                                if (nextPkg != sourcePkg)
                                {
                                    SetPackageDropTarget(nextPkg, PackageDropAction.InsertBefore);
                                    e.Effects = DragDropEffects.Move;
                                    e.Handled = true;
                                    return;
                                }
                            }
                        }
                    }

                    SetPackageDropTarget(targetPkg, action);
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

    private void PackageRow_DragLeave(object sender, DragEventArgs e)
    {
        // Drop indicators are updated continuously in DragOver; no clearing on transient row leave
    }

    private void PackageRow_Drop(object sender, DragEventArgs e)
    {
        var targetElement = sender as FrameworkElement;
        var targetPkg = targetElement?.DataContext as DownloadPackage;

        if (IsExternalDropData(e.Data))
        {
            ProcessExternalDrop(e, targetPkg);
            return;
        }

        if (e.Data.GetDataPresent("Reepax.DownloadPackage"))
        {
            var sourcePkg = e.Data.GetData("Reepax.DownloadPackage") as DownloadPackage;
            if (sourcePkg != null && targetPkg != null && targetElement != null)
            {
                e.Handled = true;
                ClearAllDropTargets();
                var sourcePkgs = e.Data.GetData("Reepax.DownloadPackageList") as List<DownloadPackage> ?? [sourcePkg];
                if (sourcePkg == targetPkg || sourcePkgs.Contains(targetPkg)) return;

                Point pos = e.GetPosition(targetElement);
                double height = targetElement.ActualHeight;

                var action = CalculatePackageDropAction(sourcePkg, targetPkg, pos.Y, height);

                QueuePackageDrop(Dispatcher, ViewModel, sourcePkg, sourcePkgs, targetPkg, action);
                return;
            }
        }

        ClearAllDropTargets();
    }

    internal static void QueuePackageDrop(Dispatcher dispatcher, MainViewModel model, DownloadPackage source,
        List<DownloadPackage> dragged, DownloadPackage? target = null, PackageDropAction action = PackageDropAction.None)
    {
        // Defer collection mutations until the OLE drop handler has returned.
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            var visible = GetVisiblePackageDragRows(model);
            if (target != null && (!visible.Contains(target) || dragged.Contains(target))) return;
            var participants = dragged.Where(visible.Contains).ToList();
            if (!participants.Contains(source)) return;

            if (target == null)
            {
                model.MovePackagesToEnd(participants);
                return;
            }

            switch (action)
            {
                case PackageDropAction.Clip:
                    foreach (var package in participants)
                        model.ClipPackage(package, target);
                    break;
                case PackageDropAction.InsertBefore:
                    model.MovePackagesBefore(participants, target);
                    break;
                case PackageDropAction.InsertAfter:
                    model.MovePackagesAfter(participants, target);
                    break;
            }
        });
    }
}
