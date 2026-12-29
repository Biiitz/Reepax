using System.ComponentModel;
using Reepax.Services.Localization;

namespace Reepax.Models;

public partial class DownloadPackage
{
    // Status remains the transfer state used by pause/resume and the archive pipeline.
    public DownloadStatus PackageStatus
    {
        get
        {
            if (Status != DownloadStatus.Completed || Items.Count == 0 || CheckIsFullyCompleted()) return Status;
            if (IsExtractionPaused || RequiresArchivePassword) return DownloadStatus.Paused;
            if (NextTaskSteps.Any(s => s.State == NextTaskStepState.Failed)) return DownloadStatus.Failed;
            return IsExtracting || !AreDownloadsCompleted || NextTaskSteps.Any(s => s.State == NextTaskStepState.Running)
                ? DownloadStatus.Downloading : DownloadStatus.Queued;
        }
    }

    public DateTime? PackageCompletedAt => Status == DownloadStatus.Completed && PackageStatus != Status ? null : CompletedAt;

    public string PackageStatusMessage
    {
        get
        {
            if (Status != DownloadStatus.Completed || PackageStatus == DownloadStatus.Completed) return StatusMessage;
            if (RequiresArchivePassword) return Loc.Get("Status_ExtractionPasswordProtected");
            if (IsExtractionPaused) return Loc.Get("Status_ExtractionPaused");
            if (!AreDownloadsCompleted) return Loc.Get("Status_VerifyingChecksum");
            bool completedText = LocalizationService.Instance.IsKnownText(StatusMessage, "Status_Completed") ||
                LocalizationService.Instance.IsKnownText(StatusMessage, "Status_CompletedAndExtracted") ||
                LocalizationService.Instance.IsKnownText(StatusMessage, "Status_CompletedExtractionError");
            if (PackageStatus == DownloadStatus.Failed)
                return completedText ? Loc.Get("Status_Failed") : StatusMessage;
            if (IsExtracting && !completedText && !string.IsNullOrWhiteSpace(StatusMessage))
                return StatusMessage;
            var step = NextTaskSteps.FirstOrDefault(s => s.State == NextTaskStepState.Running)
                ?? NextTaskSteps.FirstOrDefault(s => s.State == NextTaskStepState.Pending);
            return step?.Name ?? Loc.Get("Status_FinalizingPackage");
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(IsFullyCompleted) or nameof(NextTaskSummary))
        {
            OnPropertyChanged(nameof(PackageStatus));
            OnPropertyChanged(nameof(PackageCompletedAt));
            OnPropertyChanged(nameof(PackageStatusMessage));
        }
        else if (e.PropertyName == nameof(StatusMessage)) OnPropertyChanged(nameof(PackageStatusMessage));
        else if (e.PropertyName == nameof(CompletedAt)) OnPropertyChanged(nameof(PackageCompletedAt));
    }
}
