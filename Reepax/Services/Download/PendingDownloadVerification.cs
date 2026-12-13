using System.IO;
using Microsoft.Win32.SafeHandles;
using Reepax.Models;
using Reepax.Services.Storage;

namespace Reepax.Services.Download;

public sealed record PendingDownloadVerification(RejectedDownloadFiles.Identity? FileIdentity, int RetryCount)
{
    internal static PendingDownloadVerification? Capture(string? path, DownloadItem item) =>
        SettingsService.Instance.Settings.EnableChecksumVerification
            ? new(RejectedDownloadFiles.CaptureIdentity(path), item.RetryCount)
            : null;

    internal SafeFileHandle OpenForVerification(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new DownloadDestinationExistsException();

        // Keep writes and replacement blocked from the identity check through verification.
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (FileIdentity != null && RejectedDownloadFiles.ReadIdentity(handle) == FileIdentity &&
            RejectedDownloadFiles.CaptureIdentity(path) == FileIdentity)
            return handle;

        handle.Dispose();
        throw new DownloadDestinationExistsException();
    }
}
