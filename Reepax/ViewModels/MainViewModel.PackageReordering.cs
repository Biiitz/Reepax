using System.Windows;
using Reepax.Models;
using Reepax.Services.Storage;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    private bool _isReorderingPackages = false;

    /// <summary>
    /// Checks whether clipping preserves the single-level package hierarchy.
    /// </summary>
    public static bool CanClip(DownloadPackage source, DownloadPackage target)
    {
        if (source == null || target == null)
            return false;

        if (source.Id == target.Id)
            return false;

        return !target.IsClipped && source.ClippedPackages.Count == 0;
    }

    /// <summary>
    /// Clips a package to a parent target package.
    /// </summary>
    public void ClipPackage(DownloadPackage packageToClip, DownloadPackage targetParent)
    {
        if (!CanClip(packageToClip, targetParent))
            return;

        _isReorderingPackages = true;
        try
        {
            // If package was already clipped to another package, remove it from old parent
            if (packageToClip.ParentPackageId.HasValue)
            {
                var oldParent = Packages.FirstOrDefault(p => p.Id == packageToClip.ParentPackageId.Value);
                oldParent?.ClippedPackages.Remove(packageToClip);
            }

            // Detach from RootPackages first so old visual tree is unhooked BEFORE IsClipped flips
            RootPackages.Remove(packageToClip);

            packageToClip.ParentPackageId = targetParent.Id;
            packageToClip.ParentPackageName = targetParent.Name;

            if (!targetParent.ClippedPackages.Contains(packageToClip))
            {
                targetParent.ClippedPackages.Add(packageToClip);
            }

            // Reorder in full Packages list so the clipped child is adjacent to its parent
            MoveInPackagesList(packageToClip, targetParent, insertBefore: false);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        DownloadPersistenceService.Instance.RequestSave();

        // Magnetic snap effect
        TriggerPackageSnapAnimation(packageToClip);
    }

    /// <summary>
    /// Unclips a clipped package from its parent package, making it a root package again.
    /// </summary>
    public void UnclipPackage(DownloadPackage packageToUnclip)
    {
        if (packageToUnclip == null || !packageToUnclip.ParentPackageId.HasValue)
            return;

        var parent = Packages.FirstOrDefault(p => p.Id == packageToUnclip.ParentPackageId.Value);

        _isReorderingPackages = true;
        try
        {
            parent?.ClippedPackages.Remove(packageToUnclip);

            packageToUnclip.ParentPackageId = null;
            packageToUnclip.ParentPackageName = null;

            if (MatchesFilter(packageToUnclip) && !RootPackages.Contains(packageToUnclip))
            {
                int insertIdx = -1;
                if (parent != null)
                {
                    int parentRootIdx = RootPackages.IndexOf(parent);
                    if (parentRootIdx >= 0)
                    {
                        insertIdx = parentRootIdx + 1;
                    }
                }

                if (insertIdx >= 0 && insertIdx <= RootPackages.Count)
                {
                    RootPackages.Insert(insertIdx, packageToUnclip);
                }
                else
                {
                    RootPackages.Add(packageToUnclip);
                }
            }

            // In Packages: position packageToUnclip right after parent (and any remaining clipped children)
            if (parent != null && Packages.Contains(packageToUnclip) && Packages.Contains(parent))
            {
                MoveInPackagesList(packageToUnclip, parent, insertBefore: false);
            }
        }
        finally
        {
            _isReorderingPackages = false;
        }

        DownloadPersistenceService.Instance.RequestSave();
        TriggerPackageUnclipAnimation(packageToUnclip);
    }

    /// <summary>
    /// Moves a package immediately before the specified target package.
    /// Unclips the package if it was clipped, clears active column sorting, and persists the new order.
    /// </summary>
    public void MovePackageBefore(DownloadPackage packageToMove, DownloadPackage targetPackage)
    {
        if (packageToMove == null || targetPackage == null || packageToMove == targetPackage)
            return;

        int oldIndex = RootPackages.IndexOf(packageToMove);
        bool wasClipped = packageToMove.ParentPackageId.HasValue;

        if (wasClipped && packageToMove.ParentPackageId == targetPackage.ParentPackageId)
        {
            MoveClippedSiblings([packageToMove], targetPackage, insertBefore: true);
            return;
        }

        // If package was clipped, unclip it so it becomes a root package
        if (packageToMove.ParentPackageId.HasValue)
        {
            var oldParent = Packages.FirstOrDefault(p => p.Id == packageToMove.ParentPackageId.Value);
            oldParent?.ClippedPackages.Remove(packageToMove);
            packageToMove.ParentPackageId = null;
            packageToMove.ParentPackageName = null;
        }

        // If target package is clipped to another parent, resolve target to its root parent
        var effectiveTarget = targetPackage;
        if (effectiveTarget.ParentPackageId.HasValue)
        {
            effectiveTarget = Packages.FirstOrDefault(p => p.Id == effectiveTarget.ParentPackageId.Value) ?? effectiveTarget;
        }

        if (packageToMove == effectiveTarget)
            return;

        // Reset column sorting only if active so manual order is active without redundant invalidations
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        // Pre-move or insert in RootPackages for instant 1-step layout transition
        int oldRootIdx = RootPackages.IndexOf(packageToMove);
        int targetRootIdx = RootPackages.IndexOf(effectiveTarget);
        if (oldRootIdx >= 0 && targetRootIdx >= 0 && oldRootIdx != targetRootIdx)
        {
            int newRootIdx = oldRootIdx < targetRootIdx ? targetRootIdx - 1 : targetRootIdx;
            if (newRootIdx >= 0 && newRootIdx < RootPackages.Count && oldRootIdx != newRootIdx)
            {
                RootPackages.Move(oldRootIdx, newRootIdx);
            }
        }
        else if (oldRootIdx < 0 && targetRootIdx >= 0)
        {
            RootPackages.Insert(targetRootIdx, packageToMove);
        }

        // Reorder in full Packages list (including any clipped children of packageToMove)
        _isReorderingPackages = true;
        try
        {
            MoveInPackagesList(packageToMove, effectiveTarget, insertBefore: true);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        RefreshRootPackages();
        DownloadPersistenceService.Instance.RequestSave();

        int newIndex = RootPackages.IndexOf(packageToMove);
        if (newIndex != oldIndex)
        {
            bool movedUp = newIndex < oldIndex || oldIndex < 0;
            if (wasClipped)
            {
                TriggerPackageUnclipAnimation(packageToMove);
            }
            else
            {
                TriggerPackageMoveAnimation(packageToMove, movedUp);
            }
        }
    }

    /// <summary>
    /// Moves a package immediately after the specified target package (and after any of its clipped children).
    /// Unclips the package if it was clipped, clears active column sorting, and persists the new order.
    /// </summary>
    public void MovePackageAfter(DownloadPackage packageToMove, DownloadPackage targetPackage)
    {
        if (packageToMove == null || targetPackage == null || packageToMove == targetPackage)
            return;

        int oldIndex = RootPackages.IndexOf(packageToMove);
        bool wasClipped = packageToMove.ParentPackageId.HasValue;

        if (wasClipped && packageToMove.ParentPackageId == targetPackage.ParentPackageId)
        {
            MoveClippedSiblings([packageToMove], targetPackage, insertBefore: false);
            return;
        }

        // If package was clipped, unclip it so it becomes a root package
        if (packageToMove.ParentPackageId.HasValue)
        {
            var oldParent = Packages.FirstOrDefault(p => p.Id == packageToMove.ParentPackageId.Value);
            oldParent?.ClippedPackages.Remove(packageToMove);
            packageToMove.ParentPackageId = null;
            packageToMove.ParentPackageName = null;
        }

        // If target package is clipped to another parent, resolve target to its root parent
        var effectiveTarget = targetPackage;
        if (effectiveTarget.ParentPackageId.HasValue)
        {
            effectiveTarget = Packages.FirstOrDefault(p => p.Id == effectiveTarget.ParentPackageId.Value) ?? effectiveTarget;
        }

        if (packageToMove == effectiveTarget)
            return;

        // Reset column sorting only if active
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        // Pre-move or insert in RootPackages for instant 1-step layout transition
        int oldRootIdx = RootPackages.IndexOf(packageToMove);
        int targetRootIdx = RootPackages.IndexOf(effectiveTarget);
        if (oldRootIdx >= 0 && targetRootIdx >= 0 && oldRootIdx != targetRootIdx)
        {
            int newRootIdx = oldRootIdx < targetRootIdx ? targetRootIdx : targetRootIdx + 1;
            if (newRootIdx >= 0 && newRootIdx < RootPackages.Count && oldRootIdx != newRootIdx)
            {
                RootPackages.Move(oldRootIdx, newRootIdx);
            }
        }
        else if (oldRootIdx < 0 && targetRootIdx >= 0)
        {
            int insertIdx = Math.Min(targetRootIdx + 1, RootPackages.Count);
            RootPackages.Insert(insertIdx, packageToMove);
        }

        // Reorder in full Packages list (including any clipped children of packageToMove)
        _isReorderingPackages = true;
        try
        {
            MoveInPackagesList(packageToMove, effectiveTarget, insertBefore: false);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        RefreshRootPackages();
        DownloadPersistenceService.Instance.RequestSave();

        int newIndex = RootPackages.IndexOf(packageToMove);
        if (newIndex != oldIndex)
        {
            bool movedUp = oldIndex >= 0 && newIndex < oldIndex;
            if (wasClipped)
            {
                TriggerPackageUnclipAnimation(packageToMove);
            }
            else
            {
                TriggerPackageMoveAnimation(packageToMove, movedUp);
            }
        }
    }

    /// <summary>
    /// Moves a package to the very end of the download queue.
    /// </summary>
    public void MovePackageToEnd(DownloadPackage packageToMove)
    {
        if (packageToMove == null) return;

        bool wasClipped = packageToMove.ParentPackageId.HasValue;
        if (packageToMove.ParentPackageId.HasValue)
        {
            var oldParent = Packages.FirstOrDefault(p => p.Id == packageToMove.ParentPackageId.Value);
            oldParent?.ClippedPackages.Remove(packageToMove);
            packageToMove.ParentPackageId = null;
            packageToMove.ParentPackageName = null;
        }

        // Reset column sorting only if active
        if (!string.IsNullOrEmpty(SortColumn) || SortDirection.HasValue)
        {
            SortColumn = null;
            SortDirection = null;
            OnPropertyChanged(nameof(SortColumn));
            OnPropertyChanged(nameof(SortDirection));
        }

        var groupToMove = new List<DownloadPackage> { packageToMove };
        if (packageToMove.ClippedPackages.Count > 0)
        {
            groupToMove.AddRange(packageToMove.ClippedPackages);
        }

        var desiredList = new List<DownloadPackage>(Packages);
        desiredList.RemoveAll(p => groupToMove.Contains(p));
        desiredList.AddRange(groupToMove);

        _isReorderingPackages = true;
        try
        {
            SyncOrder(Packages, desiredList);
        }
        finally
        {
            _isReorderingPackages = false;
        }

        RefreshRootPackages();
        DownloadPersistenceService.Instance.RequestSave();

        if (wasClipped)
        {
            TriggerPackageUnclipAnimation(packageToMove);
        }
        else
        {
            TriggerPackageMoveAnimation(packageToMove, movedUp: false);
        }
    }

    public void MovePackagesBefore(IList<DownloadPackage> packagesToMove, DownloadPackage targetPackage)
    {
        if (targetPackage != null)
            MovePackageGroup(packagesToMove, targetPackage, insertBefore: true);
    }

    public void MovePackagesAfter(IList<DownloadPackage> packagesToMove, DownloadPackage targetPackage)
    {
        if (targetPackage != null)
            MovePackageGroup(packagesToMove, targetPackage, insertBefore: false);
    }

    public void MovePackagesToEnd(IList<DownloadPackage> packagesToMove)
    {
        MovePackageGroup(packagesToMove, null, insertBefore: false);
    }

    private void MovePackageGroup(IList<DownloadPackage> group, DownloadPackage? target, bool insertBefore)
    {
        if (group == null || group.Count == 0 || (target != null && group.Contains(target)))
            return;

        if (group.Count == 1)
        {
            MoveOne(group[0]);
            return;
        }

        if (group.Any(p => p.IsClipped))
        {
            MoveClippedSiblings(group, target, insertBefore);
            return;
        }

        var selected = group.ToHashSet();
        var roots = RootPackages.Where(selected.Contains).ToList();
        if (target != null && !insertBefore)
            roots.Reverse();
        foreach (var root in roots)
            MoveOne(root);

        void MoveOne(DownloadPackage package)
        {
            if (target == null) MovePackageToEnd(package);
            else if (insertBefore) MovePackageBefore(package, target);
            else MovePackageAfter(package, target);
        }
    }

    internal DownloadPackage? GetSiblingMoveParent(IList<DownloadPackage> group, DownloadPackage? target)
    {
        if (group.Count == 0 || group[0].ParentPackageId is not { } parentId ||
            group.Any(p => p.ParentPackageId != parentId) ||
            (target != null && target.ParentPackageId != parentId))
            return null;

        return RootPackages.FirstOrDefault(p => p.Id == parentId);
    }

    private void MoveClippedSiblings(IList<DownloadPackage> group, DownloadPackage? target, bool insertBefore)
    {
        var parent = GetSiblingMoveParent(group, target);
        if (parent == null) return;

        var original = parent.ClippedPackages.ToList();
        var selected = group.ToHashSet();
        var block = original.Where(selected.Contains).ToList();
        var desired = original.Where(p => !selected.Contains(p)).ToList();
        int index = target == null ? desired.Count : desired.IndexOf(target);
        if (block.Count != selected.Count || index < 0) return;
        if (target != null && !insertBefore) index++;

        desired.InsertRange(index, block);
        if (original.SequenceEqual(desired)) return;

        // A column sort can make the visible order differ from the saved queue.
        // Only replace this parent's child slots, even if they are not contiguous.
        var order = Packages.ToList();
        var pending = original.ToHashSet();
        int childIndex = 0;
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i].ParentPackageId != parent.Id) continue;
            if (!pending.Remove(order[i])) return;
            order[i] = desired[childIndex++];
        }
        if (pending.Count != 0) return;

        SortColumn = null;
        SortDirection = null;
        _isReorderingPackages = true;
        try
        {
            SyncOrder(parent.ClippedPackages, desired);
            SyncOrder(Packages, order);
        }
        finally
        {
            _isReorderingPackages = false;
        }
        DownloadPersistenceService.Instance.RequestSave();
        for (int i = 0; i < block.Count; i++)
        {
            int oldIndex = original.IndexOf(block[i]);
            if (oldIndex != index + i)
                TriggerPackageMoveAnimation(block[i], movedUp: index + i < oldIndex);
        }
    }

    public void TriggerPackageMoveAnimation(DownloadPackage package, bool movedUp = true)
    {
        if (package == null) return;
        package.IsJustMoved = false;
        package.IsJustMovedUp = false;
        package.IsJustMovedDown = false;

        var app = Application.Current;
        if (!DownloadPersistenceService.IsTestEnvironment && app?.Dispatcher != null &&
            app.Dispatcher.Thread?.IsAlive == true &&
            !app.Dispatcher.HasShutdownStarted &&
            !app.Dispatcher.HasShutdownFinished)
        {
            app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                package.IsJustMoved = true;
                if (movedUp)
                {
                    package.IsJustMovedUp = true;
                }
                else
                {
                    package.IsJustMovedDown = true;
                }

                _ = Task.Delay(220).ContinueWith(_ =>
                {
                    SafeDispatch(() =>
                    {
                        package.IsJustMoved = false;
                        package.IsJustMovedUp = false;
                        package.IsJustMovedDown = false;
                    });
                });
            });
        }
        else
        {
            package.IsJustMoved = true;
            if (movedUp) package.IsJustMovedUp = true;
            else package.IsJustMovedDown = true;
            if (DownloadPersistenceService.IsTestEnvironment)
            {
                package.IsJustMoved = false;
                package.IsJustMovedUp = false;
                package.IsJustMovedDown = false;
            }
        }
    }

    public void TriggerPackageSnapAnimation(DownloadPackage package)
    {
        if (package == null) return;
        package.IsJustSnapped = false;
        package.IsJustSnapped = true;

        if (!DownloadPersistenceService.IsTestEnvironment)
        {
            _ = Task.Delay(250).ContinueWith(_ =>
            {
                SafeDispatch(() =>
                {
                    package.IsJustSnapped = false;
                });
            });
        }
        else
        {
            package.IsJustSnapped = false;
        }
    }

    public void TriggerPackageUnclipAnimation(DownloadPackage package)
    {
        if (package == null) return;
        package.IsJustUnclipped = false;
        package.IsJustUnclipped = true;

        if (!DownloadPersistenceService.IsTestEnvironment)
        {
            _ = Task.Delay(250).ContinueWith(_ =>
            {
                SafeDispatch(() =>
                {
                    package.IsJustUnclipped = false;
                });
            });
        }
        else
        {
            package.IsJustUnclipped = false;
        }
    }

    private void MoveInPackagesList(DownloadPackage packageToMove, DownloadPackage targetPackage, bool insertBefore)
    {
        var groupToMove = new List<DownloadPackage> { packageToMove };
        if (packageToMove.ClippedPackages.Count > 0)
        {
            groupToMove.AddRange(packageToMove.ClippedPackages);
        }

        var desiredList = new List<DownloadPackage>(Packages);
        desiredList.RemoveAll(p => groupToMove.Contains(p));

        int targetIndex = desiredList.IndexOf(targetPackage);
        if (targetIndex < 0) targetIndex = 0;

        if (insertBefore)
        {
            desiredList.InsertRange(targetIndex, groupToMove);
        }
        else
        {
            if (targetPackage.ClippedPackages.Count > 0)
            {
                foreach (var child in targetPackage.ClippedPackages)
                {
                    int cIdx = desiredList.IndexOf(child);
                    if (cIdx > targetIndex) targetIndex = cIdx;
                }
            }
            int insertIndex = Math.Min(targetIndex + 1, desiredList.Count);
            desiredList.InsertRange(insertIndex, groupToMove);
        }

        if (groupToMove.Count == 1)
        {
            int oldIdx = Packages.IndexOf(packageToMove);
            int newIdx = desiredList.IndexOf(packageToMove);
            if (oldIdx >= 0 && newIdx >= 0 && oldIdx != newIdx)
            {
                Packages.Move(oldIdx, newIdx);
            }
        }
        else
        {
            SyncOrder(Packages, desiredList);
        }
    }

    /// <summary>
    /// Finds a suggested target package to clip onto (e.g. game name for a "[Game] - Updates" package).
    /// </summary>
    public static DownloadPackage? FindSuggestedClipTarget(DownloadPackage package, IEnumerable<DownloadPackage> candidates)
    {
        if (package == null || candidates == null)
            return null;

        var gameName = Services.Extractor.UpdateDetector.ExtractGameName(package.Name);
        if (string.IsNullOrWhiteSpace(gameName) || Services.Extractor.PackageGrouper.IsGenericOrCrypticName(gameName))
            return null;

        return candidates.FirstOrDefault(c =>
            c.Id != package.Id &&
            !c.IsClipped &&
            (string.Equals(c.Name, gameName, StringComparison.OrdinalIgnoreCase) ||
             c.Name.StartsWith(gameName, StringComparison.OrdinalIgnoreCase)));
    }
}
