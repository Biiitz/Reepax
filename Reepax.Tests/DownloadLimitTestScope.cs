using Reepax.Services.Download;
using Reepax.Services.Storage;

namespace Reepax.Tests;

internal sealed class DownloadLimitTestScope : IDisposable
{
    private readonly int _savedLimit = SettingsService.Instance.Settings.MaxConcurrentBackgroundDownloads;
    private readonly int _queueLimit = QueueManager.Instance.MaxConcurrentDownloads;

    public void Dispose()
    {
        SettingsService.Instance.Settings.MaxConcurrentBackgroundDownloads = _savedLimit;
        QueueManager.Instance.MaxConcurrentDownloads = _queueLimit;
    }
}
