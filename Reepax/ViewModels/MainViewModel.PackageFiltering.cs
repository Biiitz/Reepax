using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Reepax.Models;
using Reepax.Services.Localization;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    // Reuse file matches between UI ticks for the current query and queue.
    private readonly Dictionary<DownloadPackage, (long Revision, bool Matches)> _itemSearchMatches =
        new(ReferenceEqualityComparer.Instance);

    [ObservableProperty]
    private string _searchFilterText = string.Empty;

    [ObservableProperty]
    private DownloadStatusFilter _selectedStatusFilter = DownloadStatusFilter.All;

    public bool HasSearchFilterText => !string.IsNullOrWhiteSpace(SearchFilterText);
    public bool IsStatusFilterActive => SelectedStatusFilter != DownloadStatusFilter.All;

    public string SelectedStatusFilterText => SelectedStatusFilter switch
    {
        DownloadStatusFilter.Running => Loc.Get("Filter_Running"),
        DownloadStatusFilter.Paused => Loc.Get("Filter_Paused"),
        DownloadStatusFilter.Completed => Loc.Get("Filter_Completed"),
        DownloadStatusFilter.Failed => Loc.Get("Filter_Failed"),
        _ => Loc.Get("Filter_All")
    };

    partial void OnSearchFilterTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchFilterText));
        RefreshRootPackages();
    }

    partial void OnSelectedStatusFilterChanged(DownloadStatusFilter value)
    {
        if (_settingsService.Settings.SelectedStatusFilter != value)
        {
            _settingsService.Settings.SelectedStatusFilter = value;
            _settingsService.RequestSaveSettings();
        }

        OnPropertyChanged(nameof(IsStatusFilterActive));
        OnPropertyChanged(nameof(SelectedStatusFilterText));
        RefreshRootPackages();
    }

    [RelayCommand]
    public void ClearSearchFilter()
    {
        SearchFilterText = string.Empty;
    }

    [RelayCommand]
    public void SetStatusFilter(object? parameter)
    {
        if (parameter is DownloadStatusFilter filter)
        {
            SelectedStatusFilter = filter;
        }
        else if (parameter is string filterStr && Enum.TryParse<DownloadStatusFilter>(filterStr, true, out var parsed))
        {
            SelectedStatusFilter = parsed;
        }
    }

    public void RefreshRootPackages()
    {
        _itemSearchMatches.Clear();
        SortChangedItemLists(Packages);
        var roots = Packages.Where(p => !p.IsClipped && MatchesFilter(p)).ToList();
        SynchronizeRootPackages(roots);

        OnPropertyChanged(nameof(HasDownloads));
        OnPropertyChanged(nameof(IsDownloadsEmpty));
    }

    private bool RefreshFilteredRoots(DownloadPackage[] packages)
    {
        if ((!IsStatusFilterActive && !HasSearchFilterText) || _isReorderingPackages || IsDownloadDragInProgress)
            return false;

        var matches = packages.Where(p => !p.IsClipped && MatchesFilter(p)).ToList();
        // Compare membership without reapplying sort keys that change with progress.
        if (matches.Count == RootPackages.Count &&
            (matches.SequenceEqual(RootPackages, ReferenceEqualityComparer.Instance) ||
             new HashSet<DownloadPackage>(matches, ReferenceEqualityComparer.Instance).SetEquals(RootPackages)))
            return false;

        SynchronizeRootPackages(matches);
        return true;
    }

    private void SynchronizeRootPackages(List<DownloadPackage> roots)
    {
        var targetPackages = new HashSet<DownloadPackage>(roots, ReferenceEqualityComparer.Instance);
        var retainedPackages = new HashSet<DownloadPackage>(ReferenceEqualityComparer.Instance);

        // Preserve live instances and avoid searching the target list for each visible package.
        for (int i = RootPackages.Count - 1; i >= 0; i--)
        {
            if (!targetPackages.Contains(RootPackages[i]))
            {
                RootPackages.RemoveAt(i);
            }
            else
            {
                retainedPackages.Add(RootPackages[i]);
            }
        }

        // 2. Determine target ordering (sorted or natural queue order)
        var targetOrder = (!string.IsNullOrEmpty(SortColumn) && SortDirection.HasValue)
            ? SortPackages(roots, SortColumn, SortDirection.Value)
            : roots;

        // Search only when an existing package actually needs to move.
        for (int targetIndex = 0; targetIndex < targetOrder.Count; targetIndex++)
        {
            var targetPkg = targetOrder[targetIndex];
            if (targetIndex < RootPackages.Count && ReferenceEquals(RootPackages[targetIndex], targetPkg))
                continue;
            if (retainedPackages.Add(targetPkg))
            {
                RootPackages.Insert(targetIndex, targetPkg);
            }
            else
            {
                RootPackages.Move(RootPackages.IndexOf(targetPkg), targetIndex);
            }
        }
    }

    /// <summary>
    /// Checks whether a package matches the active search text and status filters.
    /// </summary>
    public bool MatchesFilter(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        // 1. Status Filter
        if (!MatchesStatusFilter(pkg, SelectedStatusFilter))
            return false;

        // 2. Search Text Filter
        return MatchesSearchFilter(pkg, SearchFilterText, _itemSearchMatches);
    }

    /// <summary>
    /// Checks whether a package or any of its items / clipped packages match the search query.
    /// Matches case-insensitively against package name, item file name, and item hoster/URL.
    /// </summary>
    public static bool MatchesSearchFilter(DownloadPackage pkg, string? searchText)
        => MatchesSearchFilter(pkg, searchText, null);

    private static bool MatchesSearchFilter(DownloadPackage pkg, string? searchText,
        Dictionary<DownloadPackage, (long Revision, bool Matches)>? itemMatches)
    {
        if (string.IsNullOrWhiteSpace(searchText))
            return true;

        var term = searchText.Trim();

        // 1. Package Name
        if (!string.IsNullOrEmpty(pkg.Name) && pkg.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
            return true;

        // 2. Package Items: file name, hoster, or URL
        long revision = pkg.ItemSearchRevision;
        if (itemMatches == null || !itemMatches.TryGetValue(pkg, out var cached) || cached.Revision != revision)
        {
            cached = (revision, MatchesItemSearch(pkg, term));
            if (itemMatches != null)
                itemMatches[pkg] = cached;
        }
        if (cached.Matches)
            return true;

        // 3. Clipped Sub-packages
        if (pkg.ClippedPackages != null)
        {
            foreach (var clipped in pkg.ClippedPackages)
            {
                if (MatchesSearchFilter(clipped, term, itemMatches))
                    return true;
            }
        }

        return false;
    }

    private static bool MatchesItemSearch(DownloadPackage package, string term)
    {
        foreach (var item in package.Items)
        {
            if (item.FileName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                item.HosterName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                item.OriginalUrl?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                item.DirectDownloadUrl?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks whether a package matches the specified status filter.
    /// </summary>
    public static bool MatchesStatusFilter(DownloadPackage pkg, DownloadStatusFilter filter) => filter switch
    {
        DownloadStatusFilter.All => true,
        DownloadStatusFilter.Running => IsRunningPackage(pkg),
        DownloadStatusFilter.Paused => IsPausedPackage(pkg),
        DownloadStatusFilter.Completed => IsCompletedPackage(pkg),
        DownloadStatusFilter.Failed => IsFailedPackage(pkg),
        _ => true
    };

    private static bool IsRunningPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Downloading)
            return true;

        bool hasTerminalResult = pkg.Status is DownloadStatus.Completed or DownloadStatus.Failed ||
            pkg.NextTaskSteps?.Any(step => step.State == NextTaskStepState.Failed) == true;
        if (!hasTerminalResult && IsRunningStatus(pkg.StatusMessage))
            return true;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(pkg.Id) ||
            Services.Verification.Par2RepairService.Instance.IsPackageRepairing(pkg.Id))
            return true;

        if (pkg.NextTaskSteps != null && pkg.NextTaskSteps.Any(s => s.State == NextTaskStepState.Running))
            return true;

        // Localized failure and retry messages can contain the same words as active work.
        if (pkg.Items != null && pkg.Items.Any(i => i.Status == DownloadStatus.Downloading || i.IsVerifyingIntegrity ||
            (!hasTerminalResult && i.Status != DownloadStatus.Failed && i.FailureDetails == null &&
                IsRunningStatus(i.StatusMessage))))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsRunningPackage))
            return true;

        return false;
    }

    private static bool IsRunningStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Downloading", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Extracting", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Repairing", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Verifying", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Entpack", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Reparier", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Prüf", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPausedPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Paused || pkg.Status == DownloadStatus.Aborted)
            return true;

        if (IsPausedStatus(pkg.StatusMessage))
            return true;

        if (pkg.Items != null && pkg.Items.Any(i => i.Status == DownloadStatus.Paused || i.Status == DownloadStatus.Aborted || IsPausedStatus(i.StatusMessage)))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsPausedPackage))
            return true;

        return false;
    }

    private static bool IsPausedStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Paused", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Stopped", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Pausiert", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Gestoppt", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Aborted", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Abgebrochen", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Skipped", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Übersprungen", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCompletedPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Failed || IsFailedStatus(pkg.StatusMessage))
            return false;

        if (pkg.Items.Count > 0)
            return pkg.CheckIsFullyCompleted() || pkg.ClippedPackages.Any(IsCompletedPackage);

        if (pkg.Status == DownloadStatus.Completed)
            return true;

        if (pkg.CheckIsFullyCompleted() || pkg.IsFullyCompleted)
            return true;

        if (IsCompletedStatus(pkg.StatusMessage))
            return true;

        if (pkg.NextTaskSteps != null && pkg.NextTaskSteps.Any(s => s.Key == "Extract" && s.State == NextTaskStepState.Done))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsCompletedPackage))
            return true;

        return false;
    }

    private static bool IsCompletedStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Completed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Extracted", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fertiggestellt", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fertig", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Entpackt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFailedPackage(DownloadPackage pkg)
    {
        if (pkg == null) return false;

        if (pkg.Status == DownloadStatus.Failed)
            return true;

        if (pkg.NextTaskSteps.Any(step => step.State == NextTaskStepState.Failed))
            return true;

        if (IsFailedStatus(pkg.StatusMessage))
            return true;

        if (pkg.Items != null && pkg.Items.Any(i => i.Status == DownloadStatus.Failed || IsFailedStatus(i.StatusMessage)))
            return true;

        if (pkg.ClippedPackages != null && pkg.ClippedPackages.Any(IsFailedPackage))
            return true;

        return false;
    }

    private static bool IsFailedStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("ExtractionFailed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Failed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fehler", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Fehlgeschlagen", StringComparison.OrdinalIgnoreCase) ||
               Services.Extractor.ExtractionErrorClassifier.IsExtractionErrorStatus(message);
    }
}
