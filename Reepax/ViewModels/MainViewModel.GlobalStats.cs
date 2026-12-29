using CommunityToolkit.Mvvm.ComponentModel;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.SystemIntegration;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    private int _lastCommandStateActiveCount = -1;
    private bool _lastCommandStateQueueRunning = false;
    private int _lastCommandStatePackageCount = -1;
    private bool _lastCommandStateCanPauseAll;
    private bool _lastCommandStateCanStartAll;
    private bool _lastCommandStateCanClearCompleted;

    [ObservableProperty]
    private long _totalBytes;

    [ObservableProperty]
    private long _downloadedBytes;

    [ObservableProperty]
    private double _overallProgressPercentage;

    [ObservableProperty]
    private double _overallSpeedBytesPerSecond;

    [ObservableProperty]
    private int _activeDownloadsCount;

    [ObservableProperty]
    private int _totalDownloadsCount;

    [ObservableProperty]
    private string _overallSpeedText = "0 B/s";

    [ObservableProperty]
    private string _overallActiveDownloadsText = "0/0 aktiv";

    [ObservableProperty]
    private string _overallProgressText = "Gesamt: 0%";

    private readonly record struct GlobalStats(
        long TotalBytes,
        long DownloadedBytes,
        double Speed,
        int ActiveDownloads,
        int TotalDownloads,
        int IncludedPackages,
        bool AllCompleted,
        double ProgressSum);

    public void RecalculateGlobalStats()
    {
        SafeInvoke(RecalculateGlobalStatsInternal);
    }

    public void NotifyCommandStates()
    {
        StartAllCommand.NotifyCanExecuteChanged();
        PauseAllCommand.NotifyCanExecuteChanged();
        ClearCompletedCommand.NotifyCanExecuteChanged();
        ExpandAllCommand.NotifyCanExecuteChanged();
        CollapseAllCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        TogglePauseResumeCommand.NotifyCanExecuteChanged();
        ToggleExpandCollapseAllCommand.NotifyCanExecuteChanged();
    }

    private void RecalculateGlobalStatsInternal()
    {
        var packageSnapshot = Packages.ToArray();
        var stats = CollectGlobalStats(packageSnapshot);
        TotalBytes = stats.TotalBytes;
        DownloadedBytes = stats.DownloadedBytes;
        OverallSpeedBytesPerSecond = stats.Speed;
        ActiveDownloadsCount = stats.ActiveDownloads;
        TotalDownloadsCount = stats.TotalDownloads;

        if (stats.TotalBytes > 0)
        {
            if (stats.IncludedPackages > 0 && stats.AllCompleted)
            {
                OverallProgressPercentage = 100.0;
                DownloadedBytes = TotalBytes;
            }
            else
            {
                OverallProgressPercentage = Math.Clamp((double)stats.DownloadedBytes / stats.TotalBytes * 100.0, 0, 99.99);
            }
        }
        else if (stats.IncludedPackages > 0 && stats.AllCompleted)
        {
            OverallProgressPercentage = 100.0;
        }
        else if (stats.IncludedPackages > 0)
        {
            OverallProgressPercentage = Math.Clamp(stats.ProgressSum / stats.IncludedPackages, 0, 99.99);
        }
        else
        {
            OverallProgressPercentage = 0;
        }

        // Formatted overall stats
        OverallSpeedText = FormatSpeed(stats.Speed);
        OverallActiveDownloadsText = Loc.Format("StatusBar_OverallActiveDownloads", stats.ActiveDownloads, stats.TotalDownloads);
        OverallProgressText = Loc.Format("StatusBar_OverallProgress", (int)Math.Round(OverallProgressPercentage));
        bool filterMembershipChanged = RefreshFilteredRoots(packageSnapshot);
        Overview.Refresh(force: filterMembershipChanged && Overview.Scope == DownloadOverviewScope.Filtered);

        UpdateDriveSpace(packageSnapshot, force: false);
        PostDownloadActionService.Instance.Evaluate(Packages);

        // Update Command CanExecute only on genuine state changes
        bool canPauseAll = CanPauseAll;
        bool canStartAll = CanStartAll;
        bool canClearCompleted = CanClearCompleted;
        if (_lastCommandStateActiveCount != stats.ActiveDownloads ||
            _lastCommandStateQueueRunning != IsQueueRunning ||
            _lastCommandStatePackageCount != packageSnapshot.Length ||
            _lastCommandStateCanPauseAll != canPauseAll || _lastCommandStateCanStartAll != canStartAll ||
            _lastCommandStateCanClearCompleted != canClearCompleted)
        {
            _lastCommandStateActiveCount = stats.ActiveDownloads;
            _lastCommandStateQueueRunning = IsQueueRunning;
            _lastCommandStatePackageCount = packageSnapshot.Length;
            _lastCommandStateCanPauseAll = canPauseAll;
            _lastCommandStateCanStartAll = canStartAll;
            _lastCommandStateCanClearCompleted = canClearCompleted;
            NotifyCommandStates();
            OnPropertyChanged(nameof(HasDownloads));
            OnPropertyChanged(nameof(IsDownloadsEmpty));
        }
    }

    private static GlobalStats CollectGlobalStats(DownloadPackage[] packages)
    {
        long total = 0;
        long downloaded = 0;
        double speed = 0;
        int active = 0;
        int totalItems = 0;
        int includedPackages = 0;
        bool allCompleted = true;
        double progressSum = 0;

        foreach (var package in packages)
        {
            package.RefreshStatistics();

            if (!package.IsEnabled)
                continue;

            if (package.AutoExtractArchives && package.AutoPar2Repair)
                package.RefreshPar2AvailabilityWhenDue();

            var items = package.ItemsSnapshot;
            int enabledItems = 0;
            int activeItems = 0;
            if (package.TryGetItemCounts(out var counts))
            {
                enabledItems = counts.Enabled;
                activeItems = counts.Active;
            }
            else
            {
                foreach (var item in items)
                {
                    if (!item.IsEnabled) continue;
                    enabledItems++;
                    if (item.Status == DownloadStatus.Downloading) activeItems++;
                }
            }

            if (items.Count > 0 && enabledItems == 0)
                continue;

            total += package.TotalBytes;
            downloaded += package.DownloadedBytes;
            speed += package.SpeedBytesPerSecond;
            includedPackages++;
            allCompleted &= package.PackageStatus == DownloadStatus.Completed;
            progressSum += package.ProgressPercentage;

            if (items.Count == 0)
            {
                totalItems++;
                if (package.Status == DownloadStatus.Downloading)
                    active++;
            }
            else
            {
                totalItems += enabledItems;
                active += activeItems;
            }
        }

        return new GlobalStats(total, downloaded, speed, active, totalItems, includedPackages, allCompleted, progressSum);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
        int order = 0;
        double len = bytes;
        while (len >= 1024 && order < suffixes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.#} {suffixes[order]}";
    }

    public static string FormatSpeed(double speed)
    {
        if (speed <= 0) return "0 KB/s";
        string[] suffixes = { "B/s", "KB/s", "MB/s", "GB/s" };
        int order = 0;
        double len = speed;
        while (len >= 1024 && order < suffixes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.#} {suffixes[order]}";
    }
}
