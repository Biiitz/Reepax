using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Reepax.Services.Download;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Models;

public partial class DownloadItem
{
    internal Action<string, string> RenameFile { get; set; } = File.Move;

    internal bool IsFileRenameBusy => IsUnavailableForProcessing || IsVerifyingIntegrity ||
        Status is DownloadStatus.Downloading or DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or
            DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha or DownloadStatus.WaitingForBrowser ||
        (DownloadEngine.Instance.IsDownloading(Id) && !DownloadEngine.Instance.IsBrowserResponsePaused(Id));

    internal bool RenameBeforeDownload(string name)
    {
        PartialFiles ??= new(Id, null, null);
        return Rename(name, isUserAction: false);
    }

    public bool Rename(string newName, bool isUserAction = true)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return false;
        string name = newName.Trim();
        if (name is "." or ".." || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        if (isUserAction && IsFileRenameBusy)
            return false;

        string? target = SaveFilePath;
        try
        {
            string? directory = Path.GetDirectoryName(SaveFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
                target = Path.Combine(directory, name);
            if (!string.IsNullOrWhiteSpace(SaveFilePath) && !string.IsNullOrWhiteSpace(target) &&
                !string.Equals(SaveFilePath, target, StringComparison.Ordinal))
            {
                if (QueueManager.IsInitialized &&
                    PackageImportTargets.HasOtherOwner(target, this, QueueManager.Instance.Packages))
                    return false;
                // Metadata can suggest a name before the engine has checked the original paths.
                if (!isUserAction && (Path.Exists(SaveFilePath + ".part") || Path.Exists(SaveFilePath + ".part.segments")) &&
                    PartialFiles?.Matches(this, SaveFilePath + ".part") != true) return false;
                if (!TryRenameFiles(SaveFilePath, target)) return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AppLogger.Warn("[DownloadItem] File rename could not be prepared.");
            return false;
        }

        // Publish the new identity only after every associated file has moved.
        SaveFilePath = target;
        if (isUserAction) IsCustomName = true;
        FileName = name;
        DownloadPersistenceService.Instance.RequestSave();
        return true;
    }

    internal bool CanManageDownloadFile(string path, string suffix) =>
        CanManageDownloadFile(path, suffix, out _);

    internal bool CanManageDownloadFile(string path, string suffix, out RejectedDownloadFiles.Identity? identity)
    {
        identity = null;
        if (PendingVerification is { } pending)
        {
            if (suffix != "" || pending.FileIdentity == null) return false;
            identity = RejectedDownloadFiles.CaptureIdentity(path, requireSingleLink: true);
            return identity == pending.FileIdentity;
        }
        if (RejectedFiles is { PartialCollision: false } rejected)
        {
            var expected = (rejected.Published, suffix) switch
            {
                (true, "") or (false, ".part") => rejected.Data,
                (false, ".part.segments") => rejected.Checkpoint,
                _ => null
            };
            if (expected == null) return false;
            identity = RejectedDownloadFiles.CaptureIdentity(path, requireSingleLink: true);
            if (identity != expected) return false;
        }
        if (PartialFiles is { } files)
        {
            var expected = suffix switch
            {
                ".part" => files.Data,
                ".part.segments" => files.Checkpoint,
                _ => null
            };
            if (files.ItemId != Id || expected == null) return false;
            identity ??= RejectedDownloadFiles.CaptureIdentity(path, requireSingleLink: true);
            return PartialFileId.From(identity) == expected;
        }
        return RejectedFiles?.PartialCollision != true;
    }

    private bool TryRenameFiles(string source, string target)
    {
        var moves = new List<(string Source, string Target, string Suffix)>();
        bool caseOnly = string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
        foreach (string suffix in new[] { ".part", ".part.segments", "" })
        {
            string from = source + suffix;
            string to = target + suffix;
            if ((!caseOnly && Path.Exists(to)) || Directory.Exists(from))
                return false;
            if (File.Exists(from) && CanManageDownloadFile(from, suffix)) moves.Add((from, to, suffix));
        }

        if (moves.Count > 0 && QueueManager.IsInitialized)
        {
            var packages = QueueManager.Instance.Packages;
            if (PackageImportTargets.HasOtherOwner(source, this, packages) ||
                packages.SelectMany(p => p.ExtractedFiles).Any(file =>
                    moves.Exists(move => string.Equals(move.Source, file.Path, StringComparison.OrdinalIgnoreCase))))
                return false;
        }

        void MoveChecked(string from, string to, string suffix)
        {
            if (!CanManageDownloadFile(from, suffix))
                throw new IOException("The source changed during the rename.");
            RenameFile(from, to);
        }

        int moved = 0;
        try
        {
            // Keep the completed file at its original location until sidecars are ready.
            foreach (var move in moves)
            {
                MoveChecked(move.Source, move.Target, move.Suffix);
                moved++;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            bool restored = true;
            for (int index = moved - 1; index >= 0; index--)
            {
                try { MoveChecked(moves[index].Target, moves[index].Source, moves[index].Suffix); }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                {
                    restored = false;
                }
            }
            if (!restored)
            {
                // Preserve both locations and prevent partially restored data from appearing verified.
                Status = DownloadStatus.Failed;
                CalculatedChecksum = null;
                ErrorMessage = Loc.Get("Status_ItemRenameRecoveryRequired");
                StatusMessage = ErrorMessage;
                DownloadPersistenceService.Instance.RequestSave();
            }
            AppLogger.Warn(restored ? "[DownloadItem] File rename failed; original paths were restored."
                : "[DownloadItem] File rename rollback was incomplete; all remaining files were preserved.");
            return false;
        }
    }
}
