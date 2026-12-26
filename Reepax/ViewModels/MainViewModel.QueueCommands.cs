using CommunityToolkit.Mvvm.Input;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.SystemIntegration;

namespace Reepax.ViewModels;

public partial class MainViewModel
{
    public bool CanStartAll
    {
        get
        {
            if (SelectedMainTab != AppMainTab.Downloads) return false;
            foreach (var p in Packages)
            {
                if (p.TryGetItemCounts(out var counts))
                {
                    if (counts.CanStart(_queueManager.IsRunning, IsQueueRunning)) return true;
                    continue;
                }
                foreach (var i in p.Items)
                {
                    if (i.IsEnabled &&
                        (i.Status is DownloadStatus.Paused or DownloadStatus.Failed or DownloadStatus.Aborted ||
                         (!_queueManager.IsRunning && i.Status is DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or
                             DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha) ||
                         (i.Status != DownloadStatus.Completed &&
                          i.Status != DownloadStatus.Downloading &&
                          i.Status != DownloadStatus.InBrowser &&
                          i.Status != DownloadStatus.SolvingCaptcha &&
                          (i.Status != DownloadStatus.Queued || !IsQueueRunning))))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public bool CanPauseAll
    {
        get
        {
            if (SelectedMainTab != AppMainTab.Downloads || Packages.Count == 0) return false;
            foreach (var p in Packages)
            {
                if (p.TryGetItemCounts(out var counts))
                {
                    if (counts.PausableDownload || (_queueManager.IsRunning && p.IsEnabled && counts.PausableQueued)) return true;
                    continue;
                }
                foreach (var i in p.Items)
                {
                    if (i.IsUnavailableForProcessing) continue;
                    if (i.Status == DownloadStatus.Downloading ||
                        (_queueManager.IsRunning && p.IsEnabled && i.IsEnabled &&
                         i.Status is DownloadStatus.Queued or DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or
                             DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha or DownloadStatus.WaitingForBrowser))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public bool CanTogglePauseResume => SelectedMainTab == AppMainTab.Downloads && (CanPauseAll || CanStartAll);

    [RelayCommand(CanExecute = nameof(CanTogglePauseResume))]
    public void TogglePauseResume()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        if (CanPauseAll)
        {
            PauseAll();
        }
        else
        {
            StartAll();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartAll))]
    public void StartAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        foreach (var pkg in Packages)
        {
            _queueManager.ResumePackage(pkg, processQueue: false);
        }
        Services.Extractor.ArchiveExtractionService.Instance.ResumeAllExtractions();
        _queueManager.StartQueue();
        PostDownloadActionService.Instance.NotifyWorkStarted();
        StatusSummary = Loc.Format("Status_DownloadsStarted", MaxConcurrentDownloads);
        RecalculateGlobalStats();
    }

    [RelayCommand(CanExecute = nameof(CanPauseAll))]
    public void PauseAll()
    {
        if (SelectedMainTab != AppMainTab.Downloads) return;
        Services.Extractor.ArchiveExtractionService.Instance.PauseAllExtractions();
        _queueManager.PauseAllTrickle();
        StatusSummary = Loc.Get("Status_AllDownloadsPaused");
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void StartQueue()
    {
        _queueManager.StartQueue();
    }

    [RelayCommand]
    public void StopQueue()
    {
        _queueManager.StopQueue();
    }

    [RelayCommand]
    public void ToggleItemPause(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.ToggleItemPause(item);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void PauseItem(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.PauseItem(item);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void ResumeItem(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.ResumeItem(item);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void RetryItem(DownloadItem? item)
    {
        if (item == null || item.Status == DownloadStatus.Completed)
            return;

        _queueManager.RetryItem(item);
        RecalculateGlobalStats();
    }

    internal void RetryItemWithoutLegacyMd5(DownloadItem item, string confirmedChecksum)
    {
        _queueManager.RetryItemWithoutLegacyMd5(item, confirmedChecksum);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void TogglePackagePause(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(package.Id))
        {
            if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtractionPaused(package.Id))
            {
                Services.Extractor.ArchiveExtractionService.Instance.ResumePackageExtraction(package.Id);
                package.IsExtractionPaused = false;
                package.SetNextTaskRunning("Extract");
                package.StatusMessage = Loc.Get("Status_Extracting");
                StatusSummary = Loc.Format("Status_ExtractionResumedForPackage", package.Name);
            }
            else
            {
                Services.Extractor.ArchiveExtractionService.Instance.PausePackageExtraction(package.Id);
                package.IsExtractionPaused = true;
                package.StatusMessage = Loc.Get("Status_ExtractionPaused");
                StatusSummary = Loc.Format("Status_ExtractionPausedForPackage", package.Name);
            }
            return;
        }

        if (package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        _queueManager.TogglePackagePause(package);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void PausePackage(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(package.Id))
        {
            Services.Extractor.ArchiveExtractionService.Instance.PausePackageExtraction(package.Id);
            package.IsExtractionPaused = true;
            package.StatusMessage = Loc.Get("Status_ExtractionPaused");
            StatusSummary = Loc.Format("Status_ExtractionPausedForPackage", package.Name);
            return;
        }

        if (package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        _queueManager.PausePackage(package);
        RecalculateGlobalStats();
    }

    [RelayCommand]
    public void ResumePackage(DownloadPackage? package)
    {
        if (package == null)
            return;

        if (Services.Extractor.ArchiveExtractionService.Instance.IsPackageExtracting(package.Id))
        {
            Services.Extractor.ArchiveExtractionService.Instance.ResumePackageExtraction(package.Id);
            package.IsExtractionPaused = false;
            package.SetNextTaskRunning("Extract");
            package.StatusMessage = Loc.Get("Status_Extracting");
            StatusSummary = Loc.Format("Status_ExtractionResumedForPackage", package.Name);
            return;
        }

        if (package.Status == DownloadStatus.Completed || package.CheckIsFullyCompleted())
            return;

        _queueManager.ResumePackage(package);
        PostDownloadActionService.Instance.NotifyWorkStarted();
        RecalculateGlobalStats();
    }
}
