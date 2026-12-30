using System;
using System.IO;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Reepax.Services.Localization;
using Reepax.Services.Storage;

namespace Reepax.Models;

public enum PackageColor { None, Coral, Orange, Gold, Green, Teal, Blue, Violet, Pink }

public partial class DownloadPackage : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    private string _name = string.Empty;

    public string Name
    {
        get => _name;
        set
        {
            if (!string.Equals(_name, value, StringComparison.Ordinal) && TryUpdateDirectoryForName(value) && SetProperty(ref _name, value))
                InvalidatePar2Availability();
        }
    }

    private bool _isCustomName;

    public bool IsCustomName
    {
        get => _isCustomName;
        set => SetProperty(ref _isCustomName, value);
    }

    [ObservableProperty]
    private string _saveDirectory = string.Empty;

    [ObservableProperty]
    private bool _isEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNextTasks))]
    [NotifyPropertyChangedFor(nameof(NextTaskSummary))]
    [NotifyPropertyChangedFor(nameof(NextTaskTooltip))]
    private bool _autoExtractArchives = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextTaskSummary))]
    [NotifyPropertyChangedFor(nameof(NextTaskTooltip))]
    private bool _lowResourceExtraction = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextTaskSummary))]
    [NotifyPropertyChangedFor(nameof(NextTaskTooltip))]
    private bool _deleteArchiveAfterExtraction = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextTaskSummary))]
    [NotifyPropertyChangedFor(nameof(NextTaskTooltip))]
    private bool _moveArchiveToRecycleBin = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextTaskSummary))]
    [NotifyPropertyChangedFor(nameof(NextTaskTooltip))]
    private bool _autoPar2Repair = true;

    [ObservableProperty]
    private bool _autoResolveHostLinks = false;

    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullyCompleted))]
    private bool _isExtracting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFullyCompleted))]
    private bool _isExtractionPaused;

    [ObservableProperty]
    private string? _extractionDirectory;

    private bool _isExtracted;

    /// <summary>
    /// Indicates whether the package archives have already been extracted.
    /// Returns true if manually set, if the 'Extract' NextTaskStep is Done,
    /// or if the status message reflects completion & extraction.
    /// </summary>
    public bool IsExtracted
    {
        get
        {
            if (_isExtracted)
                return true;

            for (int i = 0; NextTaskSteps != null && i < NextTaskSteps.Count; i++)
            {
                var step = NextTaskSteps[i];
                if (step.Key == "Extract" && step.State == NextTaskStepState.Done)
                    return true;
            }

            return StatusMessage == Loc.Get("Status_CompletedAndExtracted") ||
                   StatusMessage == "Fertig & Entpackt" ||
                   StatusMessage == "Completed & Extracted";
        }
        set
        {
            if (SetProperty(ref _isExtracted, value))
            {
                OnPropertyChanged(nameof(CanEditPackage));
                OnPropertyChanged(nameof(IsFullyCompleted));
            }
        }
    }

    /// <summary>ID of the parent package if this folder is clipped to another package.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClipped))]
    private Guid? _parentPackageId;

    [ObservableProperty]
    private string? _parentPackageName;

    public bool IsClipped => ParentPackageId.HasValue;

    /// <summary>Clipped sub-packages (e.g. updates, DLCs, extra packs) attached to this package.</summary>
    public ObservableCollection<DownloadPackage> ClippedPackages { get; } = new();

    /// <summary>Indicates whether another package is being dragged over this folder (to clip/combine).</summary>
    [ObservableProperty]
    private bool _isDropTarget;

    /// <summary>Indicates whether another package is being dragged above this folder (to insert before).</summary>
    [ObservableProperty]
    private bool _isDropBefore;

    /// <summary>Indicates whether another package is being dragged below this folder (to insert after).</summary>
    [ObservableProperty]
    private bool _isDropAfter;

    /// <summary>Set briefly to true to trigger the completion shine animation in XAML.</summary>
    [ObservableProperty]
    private bool _isNewlyCompleted;

    partial void OnIsNewlyCompletedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFullyCompleted));
    }

    /// <summary>Set briefly to true when the package is snapped to another folder (triggers snap & flash animation).</summary>
    [ObservableProperty]
    private bool _isJustSnapped;

    /// <summary>Set briefly to true when the package is unclipped from another folder back to root.</summary>
    [ObservableProperty]
    private bool _isJustUnclipped;

    /// <summary>Set briefly to true when the package is reordered/moved.</summary>
    [ObservableProperty]
    private bool _isJustMoved;

    /// <summary>Set briefly to true when the package is moved upwards in the queue.</summary>
    [ObservableProperty]
    private bool _isJustMovedUp;

    /// <summary>Set briefly to true when the package is moved downwards in the queue.</summary>
    [ObservableProperty]
    private bool _isJustMovedDown;

    /// <summary>Prevents duplicate notifications for the same package.</summary>
    public bool HasCompletedNotified
    {
        get => Volatile.Read(ref _hasCompletedNotified) != 0;
        set => Interlocked.Exchange(ref _hasCompletedNotified, value ? 1 : 0);
    }
    private int _hasCompletedNotified;

    internal bool TryClaimCompletionNotification() => Interlocked.CompareExchange(ref _hasCompletedNotified, 1, 0) == 0;

    [ObservableProperty]
    private string _packageIconKey = "Archive";

    [ObservableProperty]
    private PackageColor _markerColor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RequiredDiskSpaceBytes))]
    private long _totalBytes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AverageSpeedBytesPerSecond))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedFormatted))]
    private long _downloadedBytes;

    [ObservableProperty]
    private double _progressPercentage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AverageSpeedBytesPerSecond))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedFormatted))]
    private double _speedBytesPerSecond;

    [ObservableProperty]
    private double _remainingSeconds;

    [ObservableProperty]
    private DownloadStatus _status = DownloadStatus.Queued;

    partial void OnStatusChanged(DownloadStatus value)
    {
        OnPropertyChanged(nameof(CanEditPackage));
        OnPropertyChanged(nameof(IsFullyCompleted));
    }

    [ObservableProperty]
    private string _statusMessage = Loc.Get("Status_Queued");

    [ObservableProperty]
    private int _completedItemsCount;

    [ObservableProperty]
    private int _totalItemsCount;

    public long RequiredDiskSpaceBytes => TotalBytes * 3;

    public string PrimaryHosterName
    {
        get
        {
            var items = Volatile.Read(ref _itemsSnapshot);
            return items.Length > 0 ? items[0]?.HosterName ?? "Archive" : "Archive";
        }
    }

    public bool HasNextTasks => AutoExtractArchives && (NextTaskSteps.Count > 0 || !AreDownloadsCompleted);

    public string NextTaskSummary
    {
        get
        {
            if (!HasNextTasks) return string.Empty;

            var parts = new System.Collections.Generic.List<string>();
            if (AutoPar2Repair && HasPar2Files())
            {
                parts.Add(Loc.Get("NextTask_Par2Repair"));
            }
            parts.Add(LowResourceExtraction ? Loc.Get("NextTask_ExtractLowResource") : Loc.Get("NextTask_Extract"));

            if (DeleteArchiveAfterExtraction)
            {
                parts.Add(Loc.Get("NextTask_DeleteArchive"));
            }
            else if (MoveArchiveToRecycleBin)
            {
                parts.Add(Loc.Get("NextTask_MoveToRecycleBin"));
            }

            return "➔ " + string.Join(" - ", parts);
        }
    }

    public string NextTaskTooltip
    {
        get
        {
            if (!HasNextTasks) return string.Empty;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine(Loc.Get("NextTask_TooltipHeader"));
            if (AutoPar2Repair && HasPar2Files())
            {
                sb.AppendLine(Loc.Get("NextTask_TooltipPar2Repair"));
            }
            sb.AppendLine(LowResourceExtraction 
                ? Loc.Get("NextTask_TooltipExtractLowResource") 
                : Loc.Get("NextTask_TooltipExtractNormal"));

            if (DeleteArchiveAfterExtraction)
            {
                sb.AppendLine(Loc.Get("NextTask_TooltipDeleteArchive"));
            }
            else if (MoveArchiveToRecycleBin)
            {
                sb.AppendLine(Loc.Get("NextTask_TooltipRecycleArchive"));
            }

            return sb.ToString().TrimEnd();
        }
    }

    // ==================== Animated Step Indicator (Extracting / Archive Cleanup) ====================

    /// <summary>Post-download steps of the package for the animated indicator in the package row.</summary>
    public ObservableCollection<NextTaskStep> NextTaskSteps { get; } = new();

    private string _lastStepSignature = string.Empty;

    // Item IDs survive renames, moves and removal of the original archives by cleanup.
    internal HashSet<Guid>? PreviousExtractionItems { get; set; }
    internal bool IsAdditionalExtraction => PreviousExtractionItems != null && !IsExtracted;

    internal void AppendLinks(IReadOnlyCollection<DownloadItem> items)
    {
        if (items.Count == 0) return;
        if (IsExtracted && PreviousExtractionItems == null)
        {
            bool pendingRepair = NextTaskSteps.Any(step => step.Key == "Par2" && step.State != NextTaskStepState.Done);
            var repair = Services.Verification.Par2RepairService.Instance;
            PreviousExtractionItems = ItemsSnapshot.Where(item => item.IsEnabled && item.IsReadyForPostProcessing &&
                    (!pendingRepair || !(repair.IsPar2File(item.FileName) || repair.IsPar2File(item.SaveFilePath))))
                .Select(item => item.Id).ToHashSet();
        }
        HasCompletedNotified = false;
        IsNewlyCompleted = false;
        AddItems(items);
    }

    private void RefreshAdditionalExtraction()
    {
        if (PreviousExtractionItems is not { } processed) return;
        var extractor = Services.Extractor.ArchiveExtractionService.Instance;
        bool pending = ItemsSnapshot.Any(item => item.IsEnabled && !processed.Contains(item.Id) &&
            (extractor.IsArchiveFile(item.SaveFilePath) || extractor.IsArchiveFile(item.FileName)));
        if (pending == IsAdditionalExtraction || (!pending && IsExtracting)) return;

        // A provisional name can become an archive or a plain file after link resolution.
        if (pending)
        {
            HasCompletedNotified = false;
            StatusMessage = Loc.Get("Status_Queued");
        }
        foreach (var step in NextTaskSteps)
        {
            if (step.Key == "Cleanup" && HasPendingArchiveCleanup) continue;
            step.State = pending ? NextTaskStepState.Pending : NextTaskStepState.Done;
        }
        IsExtracted = !pending;
        _lastStepSignature = string.Empty;
    }

    /// <summary>
    /// Rebuilds the step list from package options if options changed.
    /// Called from RecalculateAggregates.
    /// </summary>
    public void EnsureNextTaskSteps()
    {
        RefreshAdditionalExtraction();
        bool par2Active = AutoExtractArchives && AutoPar2Repair && HasPar2Files();
        var extraction = Services.Extractor.ArchiveExtractionService.Instance;
        bool hasArchiveItems = extraction.HasExtractableArchives(this);
        if (!hasArchiveItems && !IsExtracting && RequiresArchivePassword)
            extraction.ClearPackagePasswordWait(this);
        // Resolve applicability only after all enabled downloads have finished verification.
        bool extractActive = AutoExtractArchives && (par2Active || IsExtracted || IsExtracting || RequiresArchivePassword ||
            HasPendingArchiveCleanup || !AreDownloadsCompleted || hasArchiveItems);
        var signature = $"{HasPendingArchiveCleanup}|{PendingArchiveCleanup?.RecycleArchives}|{AutoExtractArchives}|{extractActive}|{LowResourceExtraction}|{DeleteArchiveAfterExtraction}|{MoveArchiveToRecycleBin}|{AutoPar2Repair}|{par2Active}|{Loc.Get("NextTask_Extract")}|{Loc.Get("NextTask_Par2Repair")}";
        if (signature == _lastStepSignature)
            return;
        _lastStepSignature = signature;

        var existingStates = NextTaskSteps.ToDictionary(s => s.Key, s => s.State);

        NextTaskSteps.Clear();
        if (!extractActive)
        {
            if (IsExtracted || (existingStates.TryGetValue("Extract", out var preservedState) && preservedState == NextTaskStepState.Done))
            {
                NextTaskSteps.Add(new NextTaskStep
                {
                    Key = "Extract",
                    Name = LowResourceExtraction ? Loc.Get("NextTask_ExtractLowResource") : Loc.Get("NextTask_Extract"),
                    State = NextTaskStepState.Done
                });
            }
            if (HasPendingArchiveCleanup)
                NextTaskSteps.Add(CreatePendingCleanupStep(existingStates));
            NotifyNextTaskPresentationChanged();
            return;
        }

        if (par2Active)
        {
            NextTaskSteps.Add(new NextTaskStep 
            { 
                Key = "Par2",
                Name = Loc.Get("NextTask_Par2Repair"),
                State = existingStates.TryGetValue("Par2", out var pState) ? pState : NextTaskStepState.Pending
            });
        }

        NextTaskSteps.Add(new NextTaskStep 
        { 
            Key = "Extract",
            Name = LowResourceExtraction ? Loc.Get("NextTask_ExtractLowResource") : Loc.Get("NextTask_Extract"),
            State = (IsExtracted || (existingStates.TryGetValue("Extract", out var extState) && extState == NextTaskStepState.Done))
                ? NextTaskStepState.Done
                : (existingStates.TryGetValue("Extract", out var existingState) ? existingState : NextTaskStepState.Pending)
        });

        if (HasPendingArchiveCleanup)
        {
            NextTaskSteps.Add(CreatePendingCleanupStep(existingStates));
        }
        else if (DeleteArchiveAfterExtraction)
        {
            NextTaskSteps.Add(new NextTaskStep 
            { 
                Key = "Cleanup",
                Name = Loc.Get("NextTask_DeleteArchive"),
                State = existingStates.TryGetValue("Cleanup", out var clState) ? clState : NextTaskStepState.Pending
            });
        }
        else if (MoveArchiveToRecycleBin)
        {
            NextTaskSteps.Add(new NextTaskStep 
            { 
                Key = "Cleanup",
                Name = Loc.Get("NextTask_MoveToRecycleBin"),
                State = existingStates.TryGetValue("Cleanup", out var clState) ? clState : NextTaskStepState.Pending
            });
        }
        NotifyNextTaskPresentationChanged();
    }

    private void NotifyNextTaskPresentationChanged()
    {
        OnPropertyChanged(nameof(HasNextTasks));
        OnPropertyChanged(nameof(NextTaskSummary));
        OnPropertyChanged(nameof(NextTaskTooltip));
    }

    /// <summary>Resets all steps to pending (e.g. on rerun).</summary>
    public void ResetNextTasks()
    {
        EnsureNextTaskSteps();
        foreach (var step in NextTaskSteps)
        {
            step.State = NextTaskStepState.Pending;
        }
        OnPropertyChanged(nameof(IsFullyCompleted));
    }

    /// <summary>Marks a step as running (dot animation + color transition).</summary>
    public void SetNextTaskRunning(string stepKeyOrName)
    {
        foreach (var step in NextTaskSteps)
        {
            if (step.Key == stepKeyOrName || step.Name == stepKeyOrName)
            {
                step.State = NextTaskStepState.Running;
            }
        }
        OnPropertyChanged(nameof(IsFullyCompleted));
    }

    /// <summary>Marks a step as done (permanent green).</summary>
    public void SetNextTaskDone(string stepKeyOrName)
    {
        foreach (var step in NextTaskSteps)
        {
            if (step.Key == stepKeyOrName || step.Name == stepKeyOrName)
            {
                step.State = NextTaskStepState.Done;
            }
        }

        if (stepKeyOrName == "Extract")
        {
            IsExtracted = true;
        }
        OnPropertyChanged(nameof(IsFullyCompleted));
    }

    /// <summary>Marks a step as failed (permanent red).</summary>
    public void SetNextTaskFailed(string stepKeyOrName)
    {
        foreach (var step in NextTaskSteps)
        {
            if (step.Key == stepKeyOrName || step.Name == stepKeyOrName)
            {
                step.State = NextTaskStepState.Failed;
            }
        }
        OnPropertyChanged(nameof(IsFullyCompleted));
    }


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Duration))]
    [NotifyPropertyChangedFor(nameof(DurationFormatted))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedBytesPerSecond))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedFormatted))]
    private DateTime? _startedAt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Duration))]
    [NotifyPropertyChangedFor(nameof(DurationFormatted))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedBytesPerSecond))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedFormatted))]
    private DateTime? _completedAt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Duration))]
    [NotifyPropertyChangedFor(nameof(DurationFormatted))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedBytesPerSecond))]
    [NotifyPropertyChangedFor(nameof(AverageSpeedFormatted))]
    private long _elapsedDurationMs;

    /// <summary>
    /// Transient UTC timestamp marking when the package's current active download session started.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? CurrentSessionStartedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public void StartDownloadSession()
    {
        if (!CurrentSessionStartedAt.HasValue)
        {
            CurrentSessionStartedAt = DateTime.UtcNow;
            StartedAt ??= DateTime.Now;
            OnPropertyChanged(nameof(Duration));
            OnPropertyChanged(nameof(DurationFormatted));
        }
    }

    public void RecordSessionDuration()
    {
        if (CurrentSessionStartedAt.HasValue)
        {
            var sessionMs = (long)(DateTime.UtcNow - CurrentSessionStartedAt.Value).TotalMilliseconds;
            if (sessionMs > 0)
            {
                ElapsedDurationMs += sessionMs;
            }
            CurrentSessionStartedAt = null;
            OnPropertyChanged(nameof(Duration));
            OnPropertyChanged(nameof(DurationFormatted));
        }
    }

    public TimeSpan Duration
    {
        get
        {
            long totalMs = ElapsedDurationMs;
            if (Status == DownloadStatus.Downloading)
            {
                if (CurrentSessionStartedAt.HasValue)
                {
                    var cur = (DateTime.UtcNow - CurrentSessionStartedAt.Value).TotalMilliseconds;
                    if (cur > 0) totalMs += (long)cur;
                }
            }
            if (totalMs > 0)
                return TimeSpan.FromMilliseconds(totalMs);

            if (Status == DownloadStatus.Completed && CompletedAt.HasValue && StartedAt.HasValue && CompletedAt.Value >= StartedAt.Value)
                return CompletedAt.Value - StartedAt.Value;

            if (!_progressCache.TryGetDuration(out long sumTicks))
            {
                sumTicks = 0;
                foreach (var item in Volatile.Read(ref _itemsSnapshot))
                    sumTicks = checked(sumTicks + item.Duration.Ticks);
            }
            if (sumTicks > 0)
                return TimeSpan.FromTicks(sumTicks);

            return TimeSpan.Zero;
        }
    }

    public string DurationFormatted
    {
        get
        {
            var d = Duration;
            if (d.TotalSeconds <= 0) return "--";
            if (d.TotalHours >= 1) return $"{(int)d.TotalHours}h {d.Minutes:D2}m {d.Seconds:D2}s";
            if (d.TotalMinutes >= 1) return $"{(int)d.TotalMinutes}m {d.Seconds:D2}s";
            return $"{d.Seconds}s";
        }
    }

    public double AverageSpeedBytesPerSecond
    {
        get
        {
            var sec = Duration.TotalSeconds;
            if (sec > 0 && DownloadedBytes > 0)
                return DownloadedBytes / sec;
            return SpeedBytesPerSecond;
        }
    }

    public string AverageSpeedFormatted
    {
        get
        {
            var spd = AverageSpeedBytesPerSecond;
            if (spd <= 0) return "--";
            if (spd >= 1024 * 1024) return $"{(spd / (1024.0 * 1024.0)):F1} MB/s";
            if (spd >= 1024) return $"{(spd / 1024.0):F1} KB/s";
            return $"{spd:F0} B/s";
        }
    }

    public System.Collections.Generic.List<string> UsedHosters =>
        GetUsedHosters(Volatile.Read(ref _itemsSnapshot));

    public int DeselectedItemsCount
    {
        get
        {
            var items = Volatile.Read(ref _itemsSnapshot);
            return items.Length - GetEnabledItemCount(items);
        }
    }

    public int EnabledItemsCount => GetEnabledItemCount(Volatile.Read(ref _itemsSnapshot));

    public string ItemsCountSummary
    {
        get
        {
            var items = Volatile.Read(ref _itemsSnapshot);
            return FormatItemsCountSummary(items.Length, GetEnabledItemCount(items));
        }
    }

    public ObservableCollection<DownloadItem> Items { get; } = new();
    // The sort key can change on a worker while the UI thread is moving rows.
    internal volatile string? ItemSortProperty;
    internal ListSortDirection? SortedItemDirection { get; set; }
    private long _itemSearchRevision;
    internal long ItemSearchRevision => Interlocked.Read(ref _itemSearchRevision);
    private readonly HashSet<DownloadItem> _hookedItems = new();
    private long _nextAddedOrderIndex;

    public DownloadPackage() : this(true)
    {
    }

    private DownloadPackage(bool observeItems)
    {
        if (observeItems)
            Items.CollectionChanged += Items_CollectionChanged;
    }

    private void Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SortedItemDirection = null;
        Interlocked.Exchange(ref _itemsSnapshotDirty, 1);
        Interlocked.Exchange(ref _hosterNotificationsDirty, 1);
        if (e.Action != NotifyCollectionChangedAction.Move)
        {
            Interlocked.Increment(ref _itemSearchRevision);
            RefreshArchivePasswordSelection();
            InvalidatePar2Availability();
        }
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var item in _hookedItems)
            {
                item.PropertyChanged -= Item_PropertyChanged;
            }
            _hookedItems.Clear();

            foreach (DownloadItem item in Items)
            {
                RegisterAddedOrder(item);
                item.PackageId = Id;
                item.PropertyChanged += Item_PropertyChanged;
                _hookedItems.Add(item);
            }
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (DownloadItem item in e.OldItems)
                {
                    item.PropertyChanged -= Item_PropertyChanged;
                    _hookedItems.Remove(item);
                    if (e.Action == NotifyCollectionChangedAction.Remove)
                        ForgetRemovedArchiveCleanup(item.Id);
                }
            }

            if (e.NewItems != null)
            {
                foreach (DownloadItem item in e.NewItems)
                {
                    RegisterAddedOrder(item);
                    item.PackageId = Id;
                    item.PropertyChanged += Item_PropertyChanged;
                    _hookedItems.Add(item);
                }
            }
        }

        MarkDirty();
        if (IsDeferringItemUpdates)
            return;

        Volatile.Write(ref _itemsSnapshot, Items.ToArray());
        Interlocked.Exchange(ref _itemsSnapshotDirty, 0);
        RecalculateAggregates(force: true);
    }

    private void RegisterAddedOrder(DownloadItem item)
    {
        if (item.AddedOrderIndex <= 0)
            item.AddedOrderIndex = ++_nextAddedOrderIndex;
        else
            _nextAddedOrderIndex = Math.Max(_nextAddedOrderIndex, item.AddedOrderIndex);
    }

    // Throttle progress-driven RecalculateAggregates to at most once per 300 ms per package
    private const int ProgressRecalcIntervalMs = 300;
    private long _lastAggregateRecalcTicks; // Environment.TickCount64 of the last aggregation
    private volatile bool _isAggregatesDirty = true;
    private int _asyncRecalcQueued;

    public bool IsDirty => _isAggregatesDirty || Interlocked.Read(ref _publishedProgressRevision) != _progressCache.Revision;

    public void MarkDirty()
    {
        _progressCache.Invalidate();
        _isAggregatesDirty = true;
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Display-only changes do not alter aggregate contributions.
        if (e.PropertyName is nameof(DownloadItem.ChecksumVerificationSummary) or nameof(DownloadItem.StatusMessage)) return;
        if (sender is DownloadItem item && IsProgressProperty(e.PropertyName))
            _progressCache.Update(item);
        else
            _progressCache.Invalidate();
        _isAggregatesDirty = true;

        bool allPropertiesChanged = string.IsNullOrEmpty(e.PropertyName);
        if (ItemSortProperty is { } key && (allPropertiesChanged || e.PropertyName == key ||
            (key == nameof(DownloadItem.Duration) && e.PropertyName == nameof(DownloadItem.Status))))
            ItemSortProperty = null;

        if (allPropertiesChanged || e.PropertyName is nameof(DownloadItem.FileName) or nameof(DownloadItem.HosterName)
            or nameof(DownloadItem.OriginalUrl) or nameof(DownloadItem.DirectDownloadUrl))
            Interlocked.Increment(ref _itemSearchRevision);

        if (allPropertiesChanged || e.PropertyName is nameof(DownloadItem.FileName) or nameof(DownloadItem.SaveFilePath) or
            nameof(DownloadItem.IsEnabled) or nameof(DownloadItem.IsUnavailableForProcessing) ||
            (e.PropertyName is nameof(DownloadItem.Status) or nameof(DownloadItem.IsVerifyingIntegrity) &&
                sender is DownloadItem changed && Services.Extractor.ArchiveExtractionService.Instance.IsArchiveFile(changed.SaveFilePath)))
            InvalidatePar2Availability();

        if (allPropertiesChanged || e.PropertyName is nameof(DownloadItem.HosterName))
        {
            Interlocked.Exchange(ref _hosterNotificationsDirty, 1);
            SafeInvokeAsync(() => PublishHosterChanges(Volatile.Read(ref _itemsSnapshot)));
            if (!allPropertiesChanged)
                return;
        }

        if (e.PropertyName is nameof(DownloadItem.FileName))
        {
            if (!IsCustomName)
            {
                SafeInvokeAsync(() => Reepax.Services.Extractor.LinkMetadataResolverService.TryUpdatePackageName(this));
            }
            return;
        }

        if (e.PropertyName == nameof(DownloadItem.IsTransferActive))
        {
            SafeInvokeAsync(() =>
            {
                if (IsEnabled && Volatile.Read(ref _itemsSnapshot).Any(item => item.IsEnabled && item.IsTransferActive))
                    StartDownloadSession();
                else
                    RecordSessionDuration();
                PublishTimeChanges();
            });
            return;
        }

        if (allPropertiesChanged || e.PropertyName is nameof(DownloadItem.Status) or
            nameof(DownloadItem.IsVerifyingIntegrity) or
            nameof(DownloadItem.IsEnabled))
        {
            if (e.PropertyName == nameof(DownloadItem.IsEnabled) &&
                sender is DownloadItem archiveItem &&
                Services.Extractor.ArchiveExtractionService.Instance.IsArchiveFile(archiveItem.SaveFilePath))
                RefreshArchivePasswordSelection();
            // Structural changes: recalculate aggregates immediately (asynchronously if on a background thread)
            RecalculateAggregatesFromEvent();
            return;
        }

        if (e.PropertyName is nameof(DownloadItem.DownloadedBytes) or
            nameof(DownloadItem.TotalBytes) or
            nameof(DownloadItem.ProgressPercentage) or
            nameof(DownloadItem.SpeedBytesPerSecond) or
            nameof(DownloadItem.RemainingSeconds) or
            nameof(DownloadItem.AverageSpeedBytesPerSecond) or
            nameof(DownloadItem.AverageSpeedFormatted))
        {
            // Progress events fire ~5x per tick per item: throttle aggregation.
            // The global statistics timer publishes intermediate state.
            if (Environment.TickCount64 - Interlocked.Read(ref _lastAggregateRecalcTicks) < ProgressRecalcIntervalMs)
                return;

            RecalculateAggregatesFromEvent();
        }
    }

    private void RecalculateAggregatesFromEvent()
    {
        if (IsDeferringItemUpdates)
            return;

        var app = System.Windows.Application.Current;
        if (!Services.Storage.DownloadPersistenceService.IsTestEnvironment &&
            app?.Dispatcher != null &&
            app.Dispatcher.Thread?.IsAlive == true &&
            !app.Dispatcher.HasShutdownStarted &&
            !app.Dispatcher.HasShutdownFinished &&
            !app.Dispatcher.CheckAccess())
        {
            // Dispatch asynchronously from background threads to prevent deadlocks when UI thread awaits task completion
            if (Interlocked.CompareExchange(ref _asyncRecalcQueued, 1, 0) == 0)
            {
                Interlocked.Exchange(ref _lastAggregateRecalcTicks, Environment.TickCount64);
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    Interlocked.Exchange(ref _asyncRecalcQueued, 0);
                    try { RefreshStatisticsInternal(); } catch { }
                }), System.Windows.Threading.DispatcherPriority.DataBind);
            }
            return;
        }

        SafeInvoke(RefreshStatisticsInternal);
    }

    private static void SafeInvokeAsync(Action action)
    {
        try
        {
            var app = System.Windows.Application.Current;
            if (!Services.Storage.DownloadPersistenceService.IsTestEnvironment &&
                app?.Dispatcher != null &&
                app.Dispatcher.Thread?.IsAlive == true &&
                !app.Dispatcher.HasShutdownStarted &&
                !app.Dispatcher.HasShutdownFinished &&
                !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { action(); } catch { }
                }), System.Windows.Threading.DispatcherPriority.DataBind);
            }
            else
            {
                action();
            }
        }
        catch { }
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            var app = System.Windows.Application.Current;
            if (!Services.Storage.DownloadPersistenceService.IsTestEnvironment &&
                app?.Dispatcher != null &&
                app.Dispatcher.Thread?.IsAlive == true &&
                !app.Dispatcher.HasShutdownStarted &&
                !app.Dispatcher.HasShutdownFinished &&
                !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.Invoke(action);
            }
            else
            {
                action();
            }
        }
        catch { }
    }

    public void RecalculateAggregates(bool force = false)
    {
        if (IsDeferringItemUpdates)
            return;

        if (!force && !IsDirty && Status != DownloadStatus.Downloading && SpeedBytesPerSecond <= 0)
        {
            return;
        }

        _progressCache.Invalidate();
        Interlocked.Exchange(ref _lastAggregateRecalcTicks, Environment.TickCount64);
        SafeInvoke(RecalculateAggregatesInternal);
    }

    private const double PackageEtaSmoothingAlpha = 0.28;
    private double _smoothedPackageSpeed;
    private int _lastActiveDownloadingCount;
    private int _lastEnabledCount;

    private void RecalculateAggregatesInternal()
    {
        EnsureNextTaskSteps();

        var itemsSnapshot = Volatile.Read(ref _itemsSnapshot);
        TotalItemsCount = itemsSnapshot.Length;
        if (TotalItemsCount == 0)
        {
            _smoothedPackageSpeed = 0;
            _lastActiveDownloadingCount = 0;
            _lastEnabledCount = 0;
            TotalBytes = 0;
            DownloadedBytes = 0;
            ProgressPercentage = 0;
            SpeedBytesPerSecond = 0;
            RemainingSeconds = 0;
            CompletedItemsCount = 0;
            Status = DownloadStatus.Queued;
            _publishedEmptyStatusMessage = Loc.Get("Status_Empty");
            StatusMessage = _publishedEmptyStatusMessage;
            _progressCache.Rebuild(itemsSnapshot);
            long emptyRevision = _progressCache.Revision;
            PublishStructuralChanges(itemsSnapshot, 0);
            FinishProgressPublication(emptyRevision);
            return;
        }

        bool hasActive = false;
        bool hasCaptcha = false;
        bool hasError = false;
        foreach (var item in itemsSnapshot)
        {
            if (item.Status == DownloadStatus.Completed && item.TotalBytes <= 0 && item.DownloadedBytes > 0)
                item.TotalBytes = item.DownloadedBytes;
            if (!item.IsEnabled) continue;
            hasActive |= item.Status == DownloadStatus.Downloading;
            hasCaptcha |= item.Status is DownloadStatus.InBrowser or DownloadStatus.InBrowserSlot1 or
                DownloadStatus.InBrowserSlot2 or DownloadStatus.SolvingCaptcha or DownloadStatus.WaitingForBrowser;
            hasError |= item.Status is DownloadStatus.Failed or DownloadStatus.Aborted;
        }

        _progressCache.Rebuild(itemsSnapshot);
        _progressCache.TryGet(out var cachedProgress, out _, out long revision);
        int enabledCount = cachedProgress.Enabled;
        ApplyProgressTotals(cachedProgress);

        if (!IsEnabled)
        {
            Status = DownloadStatus.Paused;
            StatusMessage = Loc.Get("Status_Skipped");
            SpeedBytesPerSecond = 0;
            RemainingSeconds = 0;
            _smoothedPackageSpeed = 0;
        }
        else if (itemsSnapshot.Length > 0 && enabledCount == 0)
        {
            Status = DownloadStatus.Paused;
            StatusMessage = Loc.Get("Status_Skipped");
            SpeedBytesPerSecond = 0;
            RemainingSeconds = 0;
            _smoothedPackageSpeed = 0;
        }
        else if (itemsSnapshot.Length == 0)
        {
            // Package has no items: preserve current status and status message
            SpeedBytesPerSecond = 0;
            RemainingSeconds = 0;
            _smoothedPackageSpeed = 0;
        }
        else if (enabledCount > 0 && itemsSnapshot.Where(i => i.IsEnabled).All(i => i.Status == DownloadStatus.Completed))
        {
            _smoothedPackageSpeed = 0;
            RecordSessionDuration();
            Status = DownloadStatus.Completed;
            ProgressPercentage = 100;
            if (TotalBytes > 0)
            {
                DownloadedBytes = TotalBytes;
            }
            else if (DownloadedBytes > 0)
            {
                TotalBytes = DownloadedBytes;
            }
            var maxItemCompletedAt = itemsSnapshot
                .Where(i => i.IsEnabled && i.CompletedAt.HasValue)
                .Select(i => i.CompletedAt!.Value)
                .DefaultIfEmpty(CompletedAt ?? DateTime.Now)
                .Max();
            CompletedAt = maxItemCompletedAt;
            if (NextTaskSteps.Count > 0 && NextTaskSteps.All(s => s.State == NextTaskStepState.Done))
            {
                StatusMessage = Loc.Get("Status_CompletedAndExtracted");
            }
            else if (StatusMessage != Loc.Get("Status_CompletedAndExtracted") &&
                     StatusMessage != "Fertig & Entpackt" &&
                     StatusMessage != "Completed & Extracted" &&
                     !LocalizationService.Instance.IsKnownText(StatusMessage, "Status_CompletedExtractionError") &&
                     !NextTaskSteps.Any(step => step.Key == "Cleanup" && step.State == NextTaskStepState.Failed) &&
                     !Services.Extractor.ExtractionErrorClassifier.IsExtractionErrorStatus(StatusMessage) &&
                     !RequiresArchivePassword &&
                     StatusMessage != Loc.Get("Status_Extracting"))
            {
                StatusMessage = Loc.Get("Status_Completed");
            }
            SpeedBytesPerSecond = 0;
            RemainingSeconds = 0;

            if (CheckIsFullyCompleted() && !HasCompletedNotified)
            {
                try
                {
                    if (Services.Download.QueueManager.IsInitialized)
                    {
                        Services.Download.QueueManager.Instance.NotifyPackageCompletionIfEligible(this);
                    }
                }
                catch (InvalidOperationException)
                {
                    // QueueManager singleton is being instantiated (restore from downloads.json)
                }
            }
        }
        else if (hasActive)
        {
            if (itemsSnapshot.Any(item => item.IsEnabled && item.IsTransferActive)) StartDownloadSession();
            else RecordSessionDuration();
            CompletedAt = null;
            Status = DownloadStatus.Downloading;
            StatusMessage = Loc.Get("Status_DownloadingPackage");
        }
        else if (hasCaptcha)
        {
            RecordSessionDuration();
            CompletedAt = null;
            Status = DownloadStatus.SolvingCaptcha;
            StatusMessage = Loc.Get("Status_WaitingForCaptcha");
        }
        else if (hasError)
        {
            RecordSessionDuration();
            CompletedAt = null;
            Status = DownloadStatus.Failed;
            StatusMessage = Loc.Get("Status_ErrorOccurred");
        }
        else if (itemsSnapshot.Where(i => i.IsEnabled && i.Status != DownloadStatus.Completed).All(i => i.Status == DownloadStatus.Paused))
        {
            RecordSessionDuration();
            CompletedAt = null;
            Status = DownloadStatus.Paused;
            StatusMessage = Loc.Get("Status_Paused");
            SpeedBytesPerSecond = 0;
            RemainingSeconds = 0;
        }
        else
        {
            RecordSessionDuration();
            CompletedAt = null;
            Status = DownloadStatus.Queued;
            StatusMessage = Loc.Get("Status_Queued");
        }

        PublishStructuralChanges(itemsSnapshot, enabledCount);
        PublishTimeChanges();

        FinishProgressPublication(revision);
    }

    /// <summary>
    /// Checks whether the package is fully completed:
    /// - At least one enabled item exists
    /// - All enabled items are completed with no pending or failed integrity checks
    /// - All scheduled steps, including archive cleanup, have finished successfully.
    /// </summary>
    public bool CheckIsFullyCompleted()
    {
        if (RequiresArchivePassword || HasPendingArchiveCleanup || IsExtracting || IsExtractionPaused)
            return false;
        return AreDownloadsCompleted && AreAllNextTaskStepsDone();
    }

    public bool IsFullyCompleted => CheckIsFullyCompleted();

    /// <summary>
    /// Returns true if all enabled downloads are ready for post-processing.
    /// </summary>
    public bool AreDownloadsCompleted
    {
        get
        {
            if (TryGetItemCounts(out var counts))
                return counts.Enabled > 0 && counts.Ready == counts.Enabled;
            bool hasEnabledItems = false;
            foreach (var item in Volatile.Read(ref _itemsSnapshot))
            {
                if (!item.IsEnabled) continue;
                hasEnabledItems = true;
                if (!item.IsReadyForPostProcessing) return false;
            }
            return hasEnabledItems;
        }
    }

    public bool CanEditPackage
    {
        get
        {
            if (Status == DownloadStatus.Completed || IsFullyCompleted || IsExtracted)
                return false;

            if (_progressCache.TryGet(out var progress, out _))
            {
                if (progress.Enabled > 0 && progress.Completed == progress.Enabled) return false;
            }
            else
            {
                bool hasEnabledItems = false;
                bool allEnabledItemsCompleted = true;
                foreach (var item in Volatile.Read(ref _itemsSnapshot))
                {
                    if (!item.IsEnabled) continue;
                    hasEnabledItems = true;
                    if (item.Status != DownloadStatus.Completed)
                    {
                        allEnabledItemsCompleted = false;
                        break;
                    }
                }
                if (hasEnabledItems && allEnabledItemsCompleted) return false;
            }

            if (NextTaskSteps.Count > 0 && AreAllNextTaskStepsDone())
                return false;

            if (StatusMessage == Loc.Get("Status_CompletedAndExtracted") ||
                StatusMessage == "Fertig & Entpackt" ||
                StatusMessage == "Completed & Extracted")
                return false;

            return true;
        }
    }

    internal Action<string, string> RenameDirectory { get; set; } = (source, target) =>
    {
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            RelocationFileAccess.RenameDirectoryCase(source, target);
        else
            Directory.Move(source, target);
    };

    internal void RenameAfterRelocation(string name)
    {
        // The explicit destination has already been published; only commit the display name.
        IsCustomName = true;
        SetProperty(ref _name, name, nameof(Name));
        DownloadPersistenceService.Instance.RequestSave();
    }

    public bool Rename(string newName, bool isUserAction = true)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return false;

        var trimmed = newName.Trim();
        if (!TryUpdateDirectoryForName(trimmed))
            return false;

        if (isUserAction)
        {
            IsCustomName = true;
        }

        SetProperty(ref _name, trimmed, nameof(Name));
        Services.Storage.DownloadPersistenceService.Instance.RequestSave();
        return true;
    }

    private bool TryUpdateDirectoryForName(string value)
    {
        try
        {
            if (PrepareDirectoryRename(value) is { } plan)
                ApplyDirectoryRename(plan);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("[DownloadPackage] Could not rename package directory", ex);
            return false;
        }
    }

    internal PackageDirectoryMoveService.Plan? PrepareDirectoryRename(string value)
    {
        // Shared and protected directories are independent of the display name.
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(SaveDirectory) ||
            !PackageDirectoryMoveService.CanRenamePackageDirectory(this, SaveDirectory))
            return null;

        var oldDir = SaveDirectory.TrimEnd('\\', '/');
        var parentDir = Path.GetDirectoryName(oldDir);
        if (string.IsNullOrWhiteSpace(parentDir)) return null;

        var safeDir = Services.Extractor.PackageGrouper.MakeSafeDirectoryName(value.Trim());
        if (string.IsNullOrWhiteSpace(safeDir)) safeDir = value.Trim();
        var newDir = Path.Combine(parentDir, safeDir);
        if (string.Equals(oldDir, newDir, StringComparison.Ordinal)) return null;
        if (!string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase) &&
            (Path.Exists(newDir) || IsDownloadDirectoryReserved(newDir)))
            throw new IOException("Package rename target already exists.");

        return PackageDirectoryMoveService.Prepare([this],
            PackageDirectoryMoveService.GetRenamePackages(this), newDir, useExactDestination: true).Single();
    }

    internal void ApplyDirectoryRename(PackageDirectoryMoveService.Plan plan)
    {
        string oldDir = plan.Source!;
        string newDir = plan.Target;
        bool sourceExists = Directory.Exists(oldDir);
        if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
        {
            // Change only the casing of the directory entry without a temporary move.
            if (sourceExists) RenameDirectory(oldDir, newDir);
            RelocateExtractionPaths(oldDir, newDir);
            SaveDirectory = newDir;
            foreach (var (item, path) in plan.ItemPaths)
                item.SaveFilePath = Path.Combine(newDir, Path.GetRelativePath(oldDir, path));
            return;
        }

        plan = plan with { CleanSourceDirectory = sourceExists };
        bool cleaned = new PackageDirectoryMoveService()
            .ExecuteAsync(plan, RenameDirectory, moveEmptyDirectory: sourceExists).GetAwaiter().GetResult();
        plan.ApplyPaths();
        if (!cleaned) AppLogger.Warn("[DownloadPackage] Package rename left source entries in place.");
    }

    private bool IsDownloadDirectoryReserved(string directory)
    {
        if (!Services.Download.QueueManager.IsInitialized) return false;
        string root = System.IO.Path.GetFullPath(directory);
        string prefix = System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar;
        return PackageImportTargets.GetOccupiedPaths(Services.Download.QueueManager.Instance.Packages.Where(package => package != this))
            .Any(path => string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    partial void OnIsEnabledChanged(bool value)
    {
        MarkDirty();
        if (!value)
        {
            try
            {
                if (Services.Download.QueueManager.IsInitialized)
                {
                    Services.Download.QueueManager.Instance.PausePackage(this);
                }
            }
            catch (InvalidOperationException)
            {
                // QueueManager singleton is being instantiated (restore from downloads.json) -
                // package is still initializing, nothing to pause.
            }

            foreach (var item in Items.ToArray())
            {
                if (item.Status != DownloadStatus.Completed)
                {
                    item.Status = DownloadStatus.Paused;
                    item.StatusMessage = Loc.Get("Status_Skipped");
                }
            }
            Status = DownloadStatus.Paused;
            StatusMessage = Loc.Get("Status_Skipped");

            try
            {
                if (Services.Download.QueueManager.IsInitialized)
                {
                    Services.Download.QueueManager.Instance.ProcessQueue();
                }
            }
            catch (InvalidOperationException)
            {
                // QueueManager singleton is being instantiated (restore from downloads.json)
            }
        }
        else
        {
            bool isQueueActive = false;
            try
            {
                if (Services.Download.QueueManager.IsInitialized)
                {
                    isQueueActive = Services.Download.QueueManager.Instance.IsRunning;
                }
            }
            catch (InvalidOperationException)
            {
                // QueueManager singleton is being instantiated (restore from downloads.json)
            }

            foreach (var item in Items.ToArray())
            {
                if (item.Status != DownloadStatus.Completed)
                {
                    if (item.IsEnabled && isQueueActive)
                    {
                        item.Status = DownloadStatus.Queued;
                        item.StatusMessage = Loc.Get("Status_Queued");
                    }
                    else
                    {
                        item.Status = DownloadStatus.Paused;
                        item.StatusMessage = item.IsEnabled ? Loc.Get("Status_Paused") : Loc.Get("Status_Skipped");
                    }
                }
            }

            if (isQueueActive)
            {
                try
                {
                    if (Services.Download.QueueManager.IsInitialized)
                    {
                        Services.Download.QueueManager.Instance.ProcessQueue();
                    }
                }
                catch (InvalidOperationException)
                {
                    // QueueManager singleton is being instantiated (restore from downloads.json)
                }
            }
        }

        RecalculateAggregates();
        Services.Storage.DownloadPersistenceService.Instance.RequestSave();
    }

    /// <summary>
    /// Checks whether the package folder or files exist on disk.
    /// If the folder was renamed in Windows or in the app, searches the parent directory
    /// for matching folders (by package name or containing the package's downloaded files)
    /// and self-heals SaveDirectory.
    /// Returns false if the package does not exist on disk.
    /// </summary>
    public bool RefreshAndCheckExistsOnDisk() => RefreshAndCheckExistsOnDisk(true);

    internal bool RefreshAndCheckExistsOnDisk(bool persistChanges)
    {
        if (ItemsSnapshot.Any(item => item.IsPathChangePending))
            return !string.IsNullOrWhiteSpace(SaveDirectory) && Directory.Exists(SaveDirectory);
        // 1. Direct check: current SaveDirectory exists and contains files/subdirectories
        if (!string.IsNullOrWhiteSpace(SaveDirectory) && Directory.Exists(SaveDirectory))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(SaveDirectory).Any() ||
                    Items.Any(i => !string.IsNullOrEmpty(i.SaveFilePath) && File.Exists(i.SaveFilePath)))
                {
                    return true;
                }
            }
            catch { }
        }

        // 1b. Check if ExtractionDirectory exists and contains files
        if (!string.IsNullOrWhiteSpace(ExtractionDirectory) && Directory.Exists(ExtractionDirectory))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(ExtractionDirectory).Any())
                {
                    return true;
                }
            }
            catch { }
        }

        // 2. Check if any item's SaveFilePath exists and update SaveDirectory accordingly
        foreach (var item in Items)
        {
            if (!string.IsNullOrWhiteSpace(item.SaveFilePath) && File.Exists(item.SaveFilePath))
            {
                try
                {
                    var itemDir = Path.GetDirectoryName(item.SaveFilePath);
                    if (!string.IsNullOrWhiteSpace(itemDir) && Directory.Exists(itemDir))
                    {
                        ApplyRecoveredSaveDirectory(itemDir, persistChanges);
                        return true;
                    }
                }
                catch { }
            }
        }

        // 3. Folder might have been renamed in Windows Explorer or in the app
        var currentSaveDir = SaveDirectory;
        var parentDir = !string.IsNullOrWhiteSpace(currentSaveDir) ? Path.GetDirectoryName(currentSaveDir) : null;
        // A selected base directory may not exist until the first download starts.
        if (string.IsNullOrWhiteSpace(currentSaveDir))
        {
            parentDir = Services.Storage.SettingsService.Instance.Settings.DefaultDownloadDirectory;
        }

        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            // 3a. Check if folder matching package name or safe name exists in parentDir
            var safeName = Services.Extractor.PackageGrouper.MakeSafeDirectoryName(Name);
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(Name))
            {
                candidates.Add(Path.Combine(parentDir, Name));
            }
            if (!string.IsNullOrWhiteSpace(safeName) && !string.Equals(safeName, Name, StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(Path.Combine(parentDir, safeName));
            }

            foreach (var cand in candidates)
            {
                if (Directory.Exists(cand))
                {
                    try
                    {
                        if (Directory.EnumerateFileSystemEntries(cand).Any() ||
                            Items.Any(i => !string.IsNullOrEmpty(i.FileName) && File.Exists(Path.Combine(cand, i.FileName))))
                        {
                            ApplyRecoveredSaveDirectory(cand, persistChanges);
                            return true;
                        }
                    }
                    catch { }
                }
            }

            // 3b. Sibling directories search: check if any folder in parentDir contains the package's files
            var distinctiveItems = Items.Where(i => !string.IsNullOrWhiteSpace(i.FileName) &&
                                                   !string.Equals(i.FileName, "download_file", StringComparison.OrdinalIgnoreCase)).ToList();
            if (distinctiveItems.Count > 0)
            {
                try
                {
                    foreach (var sibling in Directory.EnumerateDirectories(parentDir))
                    {
                        int matches = distinctiveItems.Count(i => File.Exists(Path.Combine(sibling, i.FileName)));
                        if (matches > 0)
                        {
                            ApplyRecoveredSaveDirectory(sibling, persistChanges);
                            return true;
                        }
                    }
                }
                catch { }
            }
        }

        return false;
    }

    public void UpdateItemSaveFilePaths()
    {
        if (string.IsNullOrWhiteSpace(SaveDirectory)) return;
        foreach (var item in Items)
        {
            if (!string.IsNullOrWhiteSpace(item.FileName))
            {
                item.SaveFilePath = Path.Combine(SaveDirectory, item.FileName);
            }
        }
    }

    /// <summary>
    /// Checks whether the download/extraction folder and contained files exist on disk.
    /// Returns false if the folder does not exist or is completely empty and no files exist.
    /// </summary>
    public bool ExistsOnDisk()
    {
        return RefreshAndCheckExistsOnDisk();
    }
}

public enum PackageDropAction
{
    None,
    InsertBefore,
    Clip,
    InsertAfter
}

public enum ItemDropAction
{
    None,
    InsertBefore,
    InsertAfter
}
