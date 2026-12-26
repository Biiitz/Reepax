using System.IO;
using Reepax.Models;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Services.Download;

public partial class QueueManager
{
    internal static string? GetRetryableLegacyMd5(DownloadItem? item)
    {
        if (item is not { Status: DownloadStatus.Failed or DownloadStatus.Paused,
                IsUnavailableForProcessing: false, IsVerifyingIntegrity: false, ExpectedChecksumHasKnownSource: false,
                FailureDetails.Kind: DownloadFailureKind.ChecksumMismatch, RejectedFiles: not null,
                ExpectedChecksum: { Length: 32 } checksum })
            return null;

        return checksum.All(Uri.IsHexDigit) ? checksum : null;
    }

    private static bool PrepareRejectedDownload(DownloadItem item)
    {
        if (item.RejectedFiles == null) return true;
        if (PackagePathOperationGate.Instance.TryEnter(out var lease))
        {
            using (lease)
                if (item.RejectedFiles == null || item.RejectedFiles.TryReset(item)) return true;
        }
        item.Status = DownloadStatus.Failed;
        var failure = item.FailureDetails ?? new DownloadFailure();
        failure.RetryBlocked = true;
        item.SetDownloadFailure(failure);
        item.IsVerifyingIntegrity = false;
        DownloadPersistenceService.Instance.RequestSave();
        return false;
    }

    private async Task<IDisposable> OpenPendingVerificationAsync(DownloadItem item,
        PendingDownloadVerification pending, CancellationToken token)
    {
        using var lease = await PackagePathOperationGate.Instance.EnterAsync(token);
        string? path = item.SaveFilePath;
        if (path == null || !UiInvoke(() => !PackageImportTargets.HasOtherOwner(path, item, Packages)))
            throw new DownloadDestinationExistsException();
        try
        {
            return pending.OpenForVerification(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Report the loss first. A subsequent explicit retry can start from scratch.
            if (Path.Exists(path + ".part") || Path.Exists(path + ".part.segments"))
                throw new DownloadDestinationExistsException();
            item.CompletedAt = null;
            item.PendingVerification = null;
            throw;
        }
    }

    private void PrepareQueuedIntegrityChecks()
    {
        foreach (var package in Packages.ToArray())
        {
            if (!package.IsEnabled) continue;
            foreach (var item in package.Items.ToArray())
            {
                if (!item.IsEnabled || item.IsUnavailableForProcessing || item.Status != DownloadStatus.Queued ||
                    item.IsVerifyingIntegrity) continue;

                if (item.PendingVerification != null)
                {
                    SafeInvoke(() =>
                    {
                        if (!IsRunning || !package.IsEnabled || !item.IsEnabled || item.IsUnavailableForProcessing ||
                            item.Status != DownloadStatus.Queued || item.IsVerifyingIntegrity || item.PendingVerification == null)
                            return;
                        item.ClearDownloadFailure();
                        item.IsVerifyingIntegrity = true;
                        item.Status = DownloadStatus.Completed;
                        _ = HandleDownloadCompleted(item, isNewTransfer: false);
                    });
                }
                else if (item.RejectedFiles != null)
                    SafeInvoke(() => PrepareRejectedDownload(item));
            }
        }
    }
}
