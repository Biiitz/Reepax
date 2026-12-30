using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Reepax.Services.Localization;

namespace Reepax.Models;

public sealed record ArchiveCleanupFile(string Path, Guid? ItemId, string Suffix, string? RelativePath,
    long Length, long LastWriteTicks, bool Recycle)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Par2Sha256 { get; init; }
}

public sealed record ArchiveCleanupState(bool RecycleArchives, ArchiveCleanupFile[] Files);

public partial class DownloadPackage
{
    private ArchiveCleanupState? _pendingArchiveCleanup;

    [JsonIgnore]
    public ArchiveCleanupState? PendingArchiveCleanup
    {
        get => _pendingArchiveCleanup;
        internal set
        {
            if (!SetProperty(ref _pendingArchiveCleanup, value)) return;
            MarkDirty();
            OnPropertyChanged(nameof(HasPendingArchiveCleanup));
            OnPropertyChanged(nameof(IsFullyCompleted));
        }
    }

    private NextTaskStep CreatePendingCleanupStep(Dictionary<string, NextTaskStepState> states) => new()
    {
        Key = "Cleanup",
        Name = Loc.Get(PendingArchiveCleanup!.RecycleArchives ? "NextTask_MoveToRecycleBin" : "NextTask_DeleteArchive"),
        State = states.TryGetValue("Cleanup", out var state) ? state : NextTaskStepState.Failed
    };

    [JsonIgnore]
    public bool HasPendingArchiveCleanup => PendingArchiveCleanup?.Files is { Length: > 0 };

    private void ForgetRemovedArchiveCleanup(Guid itemId)
    {
        if (PendingArchiveCleanup?.Files is not { Length: > 0 } files ||
            !files.Any(file => file.ItemId == itemId) || Items.Any(item => item.Id == itemId))
            return;

        UpdateArchiveCleanup(file => file.ItemId != itemId);
    }

    internal void UpdateArchiveCleanup(Func<ArchiveCleanupFile, bool> keep)
    {
        // Apply retry results to the current plan so a concurrent removal cannot be undone.
        if (PendingArchiveCleanup is not { } state) return;
        var files = state.Files.Where(keep).ToArray();
        if (files.Length == 0)
        {
            SetNextTaskDone("Cleanup");
            PendingArchiveCleanup = null;
            if (IsExtracted) StatusMessage = Loc.Get("Status_CompletedAndExtracted");
        }
        else
        {
            PendingArchiveCleanup = state with { Files = files };
            SetNextTaskFailed("Cleanup");
            StatusMessage = state.RecycleArchives ? Loc.Get("Status_ArchiveRecycleFailed")
                : Loc.Format("Status_ArchiveCleanupFailed", files.Length);
        }
    }
}
