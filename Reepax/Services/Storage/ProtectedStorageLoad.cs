using System.IO;
using System.Windows;
using Reepax.Services.Localization;

namespace Reepax.Services.Storage;

// An unreadable generation may still be newer than the one we can open.
internal sealed class ProtectedStorageLoad(string primaryPath, Func<string, string, bool>? retry)
{
    internal string? ConflictPath { get; private set; }
    internal long LastSavedSequence { get; set; }

    internal string? Read(string path, out bool exists)
    {
        while (true)
        {
            string? text = DownloadPersistenceService.ReadFileWithRetry(path, out bool unavailable);
            exists = unavailable || text != null;
            if (!unavailable || ConflictPath != null) return text;

            string copy = primaryPath + $".conflict_{Guid.NewGuid():N}.bak";
            if (retry != null)
            {
                if (retry(Path.GetFileName(path), Path.GetFileName(copy))) continue;
                // The lock may have cleared while the user was reading the prompt.
                text = DownloadPersistenceService.ReadFileWithRetry(path, out unavailable);
                if (!unavailable && text != null) return text;
            }

            ConflictPath = copy;
            return null;
        }
    }

    internal static bool AskToRetry(string fileName, string copyName) =>
        MessageBox.Show(Loc.Format("Dialog_StorageRetryMessage", fileName, copyName), "Reepax",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes) == MessageBoxResult.Yes;
}
