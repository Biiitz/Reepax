using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Windows;
using Reepax.Models;
using Reepax.Services.Localization;

namespace Reepax.Services.Storage;

public class DownloadItemDto
{
    public Guid Id { get; set; }
    public Guid PackageId { get; set; }
    public string OriginalUrl { get; set; } = string.Empty;
    public string? DirectDownloadUrl { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string HosterName { get; set; } = "Unknown";
    public string HosterIconKey { get; set; } = "Globe";
    public long TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public double ProgressPercentage { get; set; }
    public DownloadStatus Status { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public DownloadFailure? FailureDetails { get; set; }
    public string? SaveFilePath { get; set; }
    public string? Cookies { get; set; }
    public DownloadCookieContext? CookieContext { get; set; }
    public string? UserAgent { get; set; }
    public string? Referer { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public long AddedOrderIndex { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public long ElapsedDurationMs { get; set; }
    public string? ExpectedChecksum { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExpectedChecksumHasKnownSource { get; set; }
    public string? CalculatedChecksum { get; set; }
    public bool IsCustomName { get; set; }
    public bool IsMetadataResolved { get; set; }
    public Download.RejectedDownloadFiles? RejectedFiles { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Download.PendingDownloadVerification? PendingVerification { get; set; }
}

public class NextTaskStepDto
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public NextTaskStepState State { get; set; } = NextTaskStepState.Pending;
}

public class DownloadPackageDto
{
    public Guid Id { get; set; }
    public Guid? ParentPackageId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsCustomName { get; set; }
    public string SaveDirectory { get; set; } = string.Empty;
    public bool RequiresRecoveredPathConfirmation { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool AutoExtractArchives { get; set; } = false;
    public bool LowResourceExtraction { get; set; } = false;
    public bool DeleteArchiveAfterExtraction { get; set; } = false;
    public bool MoveArchiveToRecycleBin { get; set; } = false;
    public string? ExtractionDirectory { get; set; }
    public bool AutoResolveHostLinks { get; set; } = true;
    public bool AutoPar2Repair { get; set; } = true;
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
    public bool IsExpanded { get; set; } = true;
    public string PackageIconKey { get; set; } = "Archive";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MarkerColor { get; set; }
    public long TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public double ProgressPercentage { get; set; }
    public DownloadStatus Status { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public long ElapsedDurationMs { get; set; }
    public bool IsExtracted { get; set; } = false;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid[]? PreviousExtractionItems { get; set; }
    public ArchiveCleanupState? PendingArchiveCleanup { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtractedPackageFile[]? ExtractedFiles { get; set; }
    public List<NextTaskStepDto> NextTaskSteps { get; set; } = new();
    public List<DownloadItemDto> Items { get; set; } = new();
}

public class DownloadPersistenceService : IDisposable
{
    private static readonly Lazy<DownloadPersistenceService> _instance = new(() => new DownloadPersistenceService());
    public static DownloadPersistenceService Instance => _instance.Value;

    public static bool IsTestEnvironment { get; set; } = AppDomain.CurrentDomain.GetAssemblies().Any(a => 
        a.GetName().Name?.Contains("xunit", StringComparison.OrdinalIgnoreCase) == true || 
        a.GetName().Name?.Contains("testhost", StringComparison.OrdinalIgnoreCase) == true || 
        a.GetName().Name?.Contains("vstest", StringComparison.OrdinalIgnoreCase) == true);

    private readonly string _downloadsFilePath;
    private readonly string _historyFilePath;
    private readonly bool _isCustomPath;
    private readonly object _fileLock = new();
    private readonly object _hookLock = new();
    private readonly HashSet<DownloadPackage> _hookedPackages = new();
    private readonly HashSet<DownloadItem> _hookedItems = new();
    private readonly Dictionary<ObservableCollection<DownloadItem>, HashSet<DownloadItem>> _collectionToItemsMap = new();
    private readonly HashSet<NextTaskStep> _hookedSteps = new();
    private readonly Dictionary<ObservableCollection<NextTaskStep>, HashSet<NextTaskStep>> _collectionToStepsMap = new();
    private NotifyCollectionChangedEventHandler? _packagesCollectionChangedHandler;
    private readonly Timer _debounceTimer;
    private readonly Action<Action> _scheduleDownloadsWrite;
    private volatile bool _isDirty;
    private volatile bool _hasDownloadsLoadFailed;
    private volatile ProtectedStorageLoad? _downloadsLoad;
    private volatile bool _hasHistoryLoadFailed;
    private long _downloadSnapshotSequence;
    private long _lastSavedDownloadsSequence;
    private long _latestHistorySaveSequence;
    private ObservableCollection<DownloadPackage>? _trackedPackages;
    private ProtectedStorageLoad? _trackedLoad;

    public bool HasDownloadsLoadFailed => _hasDownloadsLoadFailed;
    public bool HasHistoryLoadFailed => _hasHistoryLoadFailed;
    internal bool IsDirty => _isDirty;

    internal static HashSet<string> GetLogCleanupExclusions(string appDataDirectory)
    {
        var packages = Download.QueueManager.IsInitialized ? Download.QueueManager.Instance.Packages.ToArray() : [];
        var paths = PackageImportTargets.GetOccupiedPaths(packages);
        void Protect(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path)) paths.Add(Path.GetFullPath(path));
        }
        foreach (var package in packages)
        {
            Protect(package.SaveDirectory);
            Protect(package.ExtractionDirectory);
            foreach (var file in package.ExtractedFiles) Protect(file.Path);
            foreach (var file in package.PendingArchiveCleanup?.Files ?? []) Protect(file.Path);
        }

        // Settings load before the queue. Read only the saved data, without restoring or repairing packages.
        foreach (string name in new[] { "downloads.json", "history.json" })
        {
            string path = Path.Combine(appDataDirectory, name);
            string raw;
            try { raw = File.ReadAllText(path); }
            catch (FileNotFoundException)
            {
                try { raw = File.ReadAllText(path + ".bak"); }
                catch (FileNotFoundException) { continue; }
            }
            string json = SecureAppDataStorage.DecryptString(raw);
            var saved = JsonSerializer.Deserialize<List<DownloadPackageDto>>(json, _jsonOptions)
                ?? throw new InvalidDataException();
            foreach (var package in saved)
            {
                Protect(package.SaveDirectory);
                Protect(package.ExtractionDirectory);
                foreach (var file in package.ExtractedFiles ?? []) Protect(file.Path);
                foreach (var file in package.PendingArchiveCleanup?.Files ?? []) Protect(file.Path);
                foreach (var item in package.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.SaveFilePath))
                        Protect(Path.Combine(package.SaveDirectory, item.SaveFilePath));
                    Protect(Path.Combine(package.SaveDirectory, item.FileName));
                }
            }
        }
        return paths;
    }

    public static event Action<string>? OnPersistenceWarning;

    /// <summary>
    /// Reads a file with FileShare.ReadWrite and progressive backoff retries to gracefully handle transient locks (e.g. from antivirus or indexers).
    /// </summary>
    public static string? ReadFileWithRetry(string filePath, int maxAttempts = 4, int baseDelayMs = 25)
        => ReadFileWithRetry(filePath, out _, maxAttempts, baseDelayMs);

    internal static string? ReadFileWithRetry(string filePath, out bool unavailable, int maxAttempts = 4, int baseDelayMs = 25)
    {
        unavailable = false;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    filePath, 
                    FileMode.Open, 
                    FileAccess.Read, 
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < maxAttempts - 1)
                {
                    Thread.Sleep(baseDelayMs * (attempt + 1));
                }
            }
        }
        unavailable = true;
        return null;
    }

    private static void NotifyUserLoadFailure()
    {
        if (IsTestEnvironment) return;

        try
        {
            var title = Loc.Get("Dialog_DownloadsLoadFailedTitle");
            var message = Loc.Get("Dialog_DownloadsLoadFailedMessage");

            if (string.IsNullOrWhiteSpace(title) || title == "Dialog_DownloadsLoadFailedTitle")
            {
                title = "Reepax - Warnung / Warning";
            }
            if (string.IsNullOrWhiteSpace(message) || message == "Dialog_DownloadsLoadFailedMessage")
            {
                message = "Die Download-Liste ('downloads.json') konnte nicht geladen werden (Datei möglicherweise gesperrt oder beschädigt).\n" +
                          "The downloads list ('downloads.json') could not be loaded (file might be locked or corrupt).\n\n" +
                          "Um Datenverlust zu verhindern, wurde das automatische Überschreiben deaktiviert.\n" +
                          "To prevent data loss, automatic file overwriting has been disabled.";
            }

            OnPersistenceWarning?.Invoke(message);

            if (Application.Current != null && Application.Current.Dispatcher != null)
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    catch { }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
        catch { }
    }

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>JSON DTO for segment sidecar file (.part.segments) of DownloadEngine.</summary>
    private sealed class SegmentStateDto
    {
        public long Start { get; set; }
        public long End { get; set; }
        public long Done { get; set; }
    }

    /// <summary>JSON DTO for segment sidecar file (.part.segments) of DownloadEngine.</summary>
    private sealed class SegmentFileStateDto
    {
        public long TotalBytes { get; set; }
        public List<SegmentStateDto> Segments { get; set; } = new();
    }

    /// <summary>
    /// Reads the segment sidecar file (&lt;SaveFilePath&gt;.part.segments) of a chunked download
    /// and returns the sum of actually downloaded bytes (sum of Done values).
    /// Returns null if no sidecar exists or if it is invalid.
    /// Background: In multi-connection downloads, the .part file is pre-allocated to full size
    /// — file length is not an indicator of actual progress.
    /// </summary>
    public static long? GetSegmentedDownloadedBytes(string? saveFilePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(saveFilePath))
                return null;

            var segMetaPath = saveFilePath + ".part.segments";
            if (!File.Exists(segMetaPath))
                return null;

            string json;
            using (var stream = new FileStream(segMetaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
            {
                json = reader.ReadToEnd();
            }

            if (string.IsNullOrWhiteSpace(json))
                return null;

            var state = JsonSerializer.Deserialize<SegmentFileStateDto>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (state == null || state.TotalBytes <= 0 || state.Segments.Count == 0)
                return null;

            // Same validation as DownloadEngine.LoadSegmentState: continuous coverage of 0..TotalBytes-1
            long expectedStart = 0;
            long doneSum = 0;
            foreach (var seg in state.Segments)
            {
                if (seg.Start != expectedStart || seg.End < seg.Start ||
                    seg.Done < 0 || seg.Done > seg.End - seg.Start + 1)
                    return null;
                doneSum += seg.Done;
                expectedStart = seg.End + 1;
            }
            if (expectedStart != state.TotalBytes)
                return null;

            return doneSum;
        }
        catch
        {
            return null;
        }
    }

    internal static bool RestorePartialFileProgress(DownloadItem item)
    {
        if (string.IsNullOrWhiteSpace(item.SaveFilePath)) return false;
        try
        {
            var part = new FileInfo(item.SaveFilePath + ".part");
            if (!part.Exists)
            {
                item.PartFileLength = 0;
                return false;
            }

            // The sidecar records transferred bytes, while the file length includes reserved segments.
            long length = part.Length;
            long downloaded = GetSegmentedDownloadedBytes(item.SaveFilePath) ?? Math.Max(length, item.DownloadedBytes);
            item.PartFileLength = length == downloaded ? null : length;
            item.DownloadedBytes = downloaded;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public DownloadPersistenceService(string? customFilePath = null) : this(customFilePath, null)
    {
    }

    internal DownloadPersistenceService(string? customFilePath, Action<Action>? scheduleDownloadsWrite)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _downloadsFilePath = customFilePath;
            _isCustomPath = true;
            var dir = Path.GetDirectoryName(_downloadsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            _historyFilePath = Path.Combine(dir ?? "", "history.json");
        }
        else
        {
            _isCustomPath = false;
            var appDataDir = SettingsService.AppDataDirectory;
            Directory.CreateDirectory(appDataDir);
            _downloadsFilePath = Path.Combine(appDataDir, "downloads.json");
            _historyFilePath = Path.Combine(appDataDir, "history.json");
        }

        _scheduleDownloadsWrite = scheduleDownloadsWrite ?? (_isCustomPath
            ? static write => write()
            : static write => _ = Task.Run(write));
        _debounceTimer = new Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Dispose()
    {
        _debounceTimer?.Dispose();
        lock (_hookLock)
        {
            if (_trackedPackages != null && _packagesCollectionChangedHandler != null)
            {
                _trackedPackages.CollectionChanged -= _packagesCollectionChangedHandler;
            }
        }
    }

    public void TrackPackages(ObservableCollection<DownloadPackage> packages)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        lock (_hookLock)
        {
            if (_trackedPackages != null && _packagesCollectionChangedHandler != null)
            {
                _trackedPackages.CollectionChanged -= _packagesCollectionChangedHandler;
                foreach (var pkg in _hookedPackages.ToArray())
                {
                    UnhookPackageEvents(pkg);
                }
            }

            _trackedPackages = packages;
            _trackedLoad = _downloadsLoad;
            _packagesCollectionChangedHandler = (s, e) => OnTrackedPackagesCollectionChanged(s, e);
            _trackedPackages.CollectionChanged += _packagesCollectionChangedHandler;

            foreach (var pkg in packages)
            {
                HookPackageEvents(pkg);
            }
        }
    }

    private void OnTrackedPackagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        lock (_hookLock)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                foreach (var pkg in _hookedPackages.ToArray())
                {
                    UnhookPackageEvents(pkg);
                }
                if (_trackedPackages != null)
                {
                    foreach (var pkg in _trackedPackages)
                    {
                        HookPackageEvents(pkg);
                    }
                }
            }
            else if (e.Action == NotifyCollectionChangedAction.Move)
            {
                // Reordered; existing hooks remain valid
            }
            else
            {
                if (e.OldItems != null)
                {
                    foreach (DownloadPackage pkg in e.OldItems)
                    {
                        UnhookPackageEvents(pkg);
                    }
                }
                if (e.NewItems != null)
                {
                    foreach (DownloadPackage pkg in e.NewItems)
                    {
                        HookPackageEvents(pkg);
                    }
                }
            }
        }
        RequestSave();
    }

    public void HookPackageEvents(DownloadPackage pkg)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        lock (_hookLock)
        {
            if (!_hookedPackages.Add(pkg)) return;

            pkg.PropertyChanged += OnPackagePropertyChanged;
            pkg.Items.CollectionChanged += OnPackageItemsCollectionChanged;
            pkg.NextTaskSteps.CollectionChanged += OnPackageStepsCollectionChanged;

            if (!_collectionToItemsMap.TryGetValue(pkg.Items, out var itemsSet))
            {
                itemsSet = new HashSet<DownloadItem>();
                _collectionToItemsMap[pkg.Items] = itemsSet;
            }

            foreach (var item in pkg.Items)
            {
                HookItemEvents(item, pkg.Items);
            }

            if (!_collectionToStepsMap.TryGetValue(pkg.NextTaskSteps, out var stepsSet))
            {
                stepsSet = new HashSet<NextTaskStep>();
                _collectionToStepsMap[pkg.NextTaskSteps] = stepsSet;
            }

            foreach (var step in pkg.NextTaskSteps)
            {
                HookStepEvents(step, pkg.NextTaskSteps);
            }
        }
    }

    public void UnhookPackageEvents(DownloadPackage pkg)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        lock (_hookLock)
        {
            if (!_hookedPackages.Remove(pkg)) return;

            pkg.PropertyChanged -= OnPackagePropertyChanged;
            pkg.Items.CollectionChanged -= OnPackageItemsCollectionChanged;
            pkg.NextTaskSteps.CollectionChanged -= OnPackageStepsCollectionChanged;

            if (_collectionToItemsMap.TryGetValue(pkg.Items, out var itemsSet))
            {
                foreach (var item in itemsSet.ToArray())
                {
                    UnhookItemEvents(item);
                }
                _collectionToItemsMap.Remove(pkg.Items);
            }
            else
            {
                foreach (var item in pkg.Items)
                {
                    UnhookItemEvents(item);
                }
            }

            if (_collectionToStepsMap.TryGetValue(pkg.NextTaskSteps, out var stepsSet))
            {
                foreach (var step in stepsSet.ToArray())
                {
                    UnhookStepEvents(step);
                }
                _collectionToStepsMap.Remove(pkg.NextTaskSteps);
            }
            else
            {
                foreach (var step in pkg.NextTaskSteps)
                {
                    UnhookStepEvents(step);
                }
            }
        }
    }

    public void HookStepEvents(NextTaskStep step, ObservableCollection<NextTaskStep>? parentCollection)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        lock (_hookLock)
        {
            if (parentCollection != null)
            {
                if (!_collectionToStepsMap.TryGetValue(parentCollection, out var set))
                {
                    set = new HashSet<NextTaskStep>();
                    _collectionToStepsMap[parentCollection] = set;
                }
                set.Add(step);
            }

            if (_hookedSteps.Add(step))
            {
                step.PropertyChanged += OnStepPropertyChanged;
            }
        }
    }

    public void UnhookStepEvents(NextTaskStep step)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        lock (_hookLock)
        {
            if (_hookedSteps.Remove(step))
            {
                step.PropertyChanged -= OnStepPropertyChanged;
            }
        }
    }

    private void OnStepPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NextTaskStep.State))
        {
            RequestSave();
        }
    }

    private void OnPackageStepsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RequestSave();
        lock (_hookLock)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                if (sender is ObservableCollection<NextTaskStep> stepsCol)
                {
                    if (_collectionToStepsMap.TryGetValue(stepsCol, out var trackedSteps))
                    {
                        foreach (var step in trackedSteps.ToArray())
                        {
                            UnhookStepEvents(step);
                        }
                        trackedSteps.Clear();
                    }
                    foreach (var step in stepsCol)
                    {
                        HookStepEvents(step, stepsCol);
                    }
                }
            }
            else
            {
                if (e.OldItems != null)
                {
                    foreach (NextTaskStep step in e.OldItems)
                    {
                        UnhookStepEvents(step);
                        if (sender is ObservableCollection<NextTaskStep> stepsCol &&
                            _collectionToStepsMap.TryGetValue(stepsCol, out var trackedSteps))
                        {
                            trackedSteps.Remove(step);
                        }
                    }
                }
                if (e.NewItems != null)
                {
                    foreach (NextTaskStep step in e.NewItems)
                    {
                        if (sender is ObservableCollection<NextTaskStep> stepsCol)
                        {
                            HookStepEvents(step, stepsCol);
                        }
                        else
                        {
                            HookStepEvents(step, null);
                        }
                    }
                }
            }
        }
    }

    public void HookItemEvents(DownloadItem item)
    {
        HookItemEvents(item, null);
    }

    public void HookItemEvents(DownloadItem item, ObservableCollection<DownloadItem>? parentCollection)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        lock (_hookLock)
        {
            if (parentCollection != null)
            {
                if (!_collectionToItemsMap.TryGetValue(parentCollection, out var set))
                {
                    set = new HashSet<DownloadItem>();
                    _collectionToItemsMap[parentCollection] = set;
                }
                set.Add(item);
            }

            if (_hookedItems.Add(item))
            {
                item.PropertyChanged += OnItemPropertyChanged;
            }
        }
    }

    public void UnhookItemEvents(DownloadItem item)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        lock (_hookLock)
        {
            if (_hookedItems.Remove(item))
            {
                item.PropertyChanged -= OnItemPropertyChanged;
            }
        }
    }

    private void OnPackagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Persist when user-configurable package metadata or extraction/post-processing options change
        if (e.PropertyName is nameof(DownloadPackage.IsEnabled) or 
            nameof(DownloadPackage.Name) or 
            nameof(DownloadPackage.SaveDirectory) or 
            nameof(DownloadPackage.RequiresRecoveredPathConfirmation) or
            nameof(DownloadPackage.IsExpanded) or
            nameof(DownloadPackage.Status) or
            nameof(DownloadPackage.StatusMessage) or
            nameof(DownloadPackage.AutoExtractArchives) or
            nameof(DownloadPackage.LowResourceExtraction) or
            nameof(DownloadPackage.DeleteArchiveAfterExtraction) or
            nameof(DownloadPackage.MoveArchiveToRecycleBin) or
            nameof(DownloadPackage.ExtractionDirectory) or
            nameof(DownloadPackage.AutoResolveHostLinks) or
            nameof(DownloadPackage.AutoPar2Repair) or
            nameof(DownloadPackage.IsCustomName) or
            nameof(DownloadPackage.PackageIconKey) or
            nameof(DownloadPackage.MarkerColor) or
            nameof(DownloadPackage.IsExtracted) or
            nameof(DownloadPackage.ParentPackageId))
        {
            RequestSave();
        }
    }

    private void OnPackageItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RequestSave();
        lock (_hookLock)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                if (sender is ObservableCollection<DownloadItem> itemsCol)
                {
                    if (_collectionToItemsMap.TryGetValue(itemsCol, out var trackedItems))
                    {
                        foreach (var item in trackedItems.ToArray())
                        {
                            UnhookItemEvents(item);
                        }
                        trackedItems.Clear();
                    }
                    foreach (var item in itemsCol)
                    {
                        HookItemEvents(item, itemsCol);
                    }
                }
            }
            else if (e.Action == NotifyCollectionChangedAction.Move)
            {
                // Reordered; existing hooks remain valid
            }
            else
            {
                if (e.OldItems != null)
                {
                    foreach (DownloadItem item in e.OldItems)
                    {
                        UnhookItemEvents(item);
                        if (sender is ObservableCollection<DownloadItem> itemsCol &&
                            _collectionToItemsMap.TryGetValue(itemsCol, out var trackedItems))
                        {
                            trackedItems.Remove(item);
                        }
                    }
                }
                if (e.NewItems != null)
                {
                    foreach (DownloadItem item in e.NewItems)
                    {
                        if (sender is ObservableCollection<DownloadItem> itemsCol)
                        {
                            HookItemEvents(item, itemsCol);
                        }
                        else
                        {
                            HookItemEvents(item);
                        }
                    }
                }
            }
        }
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadItem.IsEnabled) or 
            nameof(DownloadItem.Status) or 
            nameof(DownloadItem.FileName) or 
            nameof(DownloadItem.SaveFilePath) or 
            nameof(DownloadItem.TotalBytes))
        {
            RequestSave();
        }
    }

    public void RequestSave()
    {
        if (!_isCustomPath && IsTestEnvironment) return;
        _isDirty = true;
        try
        {
            _debounceTimer.Change(300, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    public void RequestThrottledSave()
    {
        if (!_isCustomPath && IsTestEnvironment) return;
        _isDirty = true;
        try
        {
            _debounceTimer.Change(1500, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    private void OnDebounceTimerElapsed(object? state)
    {
        if (!_isDirty || _trackedPackages == null) return;

        DownloadSnapshot? snapshot = null;

        try
        {
            snapshot = CaptureOnDispatcher<DownloadSnapshot?>(() =>
            {
                if (_trackedPackages is not { } packages) return null;
                _isDirty = false;
                return CaptureDownloads(packages);
            }, useDispatcher: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[DownloadPersistenceService] Could not capture UI state", ex);
        }

        if (snapshot is { } captured && SaveDownloadsInternal(captured)) return;

        _isDirty = true;
        try
        {
            _debounceTimer.Change(1500, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    internal static List<DownloadPackageDto> CreateDtos(IEnumerable<DownloadPackage>? packages)
    {
        if (packages == null) return new List<DownloadPackageDto>();

        if (!IsTestEnvironment)
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher != null && app.Dispatcher.Thread?.IsAlive == true && !app.Dispatcher.HasShutdownStarted && !app.Dispatcher.CheckAccess())
            {
                try
                {
                    var op = app.Dispatcher.InvokeAsync(() => CreateDtosInternal(packages));
                    if (op.Task.Wait(TimeSpan.FromMilliseconds(500)))
                    {
                        return op.Result;
                    }
                }
                catch
                {
                    // Fall back to direct snapshot
                }
            }
        }

        return CreateDtosInternal(packages);
    }

    private static List<DownloadPackageDto> CreateDtosInternal(IEnumerable<DownloadPackage> packages)
    {
        if (packages == null) return new List<DownloadPackageDto>();

        DownloadPackage[] pkgArray = SafeSnapshotCollectionCore(packages);

        var result = new List<DownloadPackageDto>(pkgArray.Length);

        foreach (var pkg in pkgArray)
        {
            if (pkg == null) continue;

            try
            {
                DownloadItem[] itemsArray = SafeSnapshotCollectionCore(pkg.Items);

                var itemDtos = new List<DownloadItemDto>(itemsArray.Length);
                foreach (var item in itemsArray)
                {
                    if (item == null) continue;

                    // Incomplete downloads are normalized to Paused (or Skipped) when saved
                    var itemStatus = item.IsReadyForPostProcessing
                        ? DownloadStatus.Completed
                        : DownloadStatus.Paused;
                    var itemStatusMsg = !item.IsEnabled ? Loc.Get("Status_Skipped") : (itemStatus == DownloadStatus.Completed ? Loc.Get("Status_Completed") : Loc.Get("Status_Paused"));

                    long downloaded = item.DownloadedBytes;
                    if (itemStatus != DownloadStatus.Completed && item.PendingVerification == null &&
                        !string.IsNullOrWhiteSpace(item.SaveFilePath))
                    {
                        var segBytes = GetSegmentedDownloadedBytes(item.SaveFilePath);
                        if (segBytes.HasValue)
                        {
                            downloaded = segBytes.Value;
                        }
                        else
                        {
                            var part = item.SaveFilePath + ".part";
                            if (File.Exists(part))
                            {
                                try
                                {
                                    var len = new FileInfo(part).Length;
                                    if (len > downloaded) downloaded = len;
                                }
                                catch { }
                            }
                        }
                    }

                    double progress = item.TotalBytes > 0 
                        ? Math.Clamp((double)downloaded / item.TotalBytes * 100.0, 0, 100) 
                        : (itemStatus == DownloadStatus.Completed ? 100.0 : 0);

                    itemDtos.Add(new DownloadItemDto
                    {
                        Id = item.Id,
                        PackageId = item.PackageId != Guid.Empty ? item.PackageId : pkg.Id,
                        OriginalUrl = item.OriginalUrl,
                        DirectDownloadUrl = item.DirectDownloadUrl,
                        FileName = item.FileName,
                        HosterName = item.HosterName,
                        HosterIconKey = item.HosterIconKey,
                        TotalBytes = item.TotalBytes,
                        DownloadedBytes = downloaded,
                        ProgressPercentage = progress,
                        Status = itemStatus,
                        StatusMessage = itemStatusMsg,
                        ErrorMessage = item.ErrorMessage,
                        FailureDetails = item.FailureDetails,
                        SaveFilePath = item.SaveFilePath,
                        Cookies = item.Cookies,
                        CookieContext = item.GetCookieContext(),
                        UserAgent = item.UserAgent,
                        Referer = item.Referer,
                        IsEnabled = item.IsEnabled,
                        CreatedAt = item.CreatedAt,
                        AddedOrderIndex = item.AddedOrderIndex,
                        StartedAt = item.StartedAt,
                        CompletedAt = item.CompletedAt,
                        ElapsedDurationMs = item.ElapsedDurationMs > 0 ? item.ElapsedDurationMs : (long)item.Duration.TotalMilliseconds,
                        ExpectedChecksum = item.ExpectedChecksum,
                        ExpectedChecksumHasKnownSource = item.ExpectedChecksumHasKnownSource,
                        CalculatedChecksum = item.CalculatedChecksum,
                        RejectedFiles = item.RejectedFiles,
                        PendingVerification = itemStatus == DownloadStatus.Completed || item.RejectedFiles != null
                            ? null : item.PendingVerification,
                        IsCustomName = item.IsCustomName,
                        IsMetadataResolved = item.IsMetadataResolved || item.TotalBytes > 0 || item.DownloadedBytes > 0 || itemStatus == DownloadStatus.Completed
                    });
                }

                long pkgTotal = itemDtos.Sum(i => i.TotalBytes);
                long pkgDownloaded = itemDtos.Sum(i => i.DownloadedBytes);
                bool isFullyCompleted = (itemDtos.Count > 0 && itemDtos.Where(i => i.IsEnabled).All(i => i.Status == DownloadStatus.Completed));
                var pkgStatus = isFullyCompleted ? DownloadStatus.Completed : DownloadStatus.Paused;
                double pkgProgress = isFullyCompleted ? 100.0 : Math.Clamp(pkg.ProgressPercentage, 0, 99.99);
                string pkgStatusMsg;
                if (!pkg.IsEnabled)
                {
                    pkgStatusMsg = Loc.Get("Status_Skipped");
                }
                else if (pkgStatus == DownloadStatus.Completed)
                {
                    if (!string.IsNullOrWhiteSpace(pkg.StatusMessage) &&
                        pkg.StatusMessage != Loc.Get("Status_Paused") &&
                        pkg.StatusMessage != Loc.Get("Status_Downloading") &&
                        pkg.StatusMessage != Loc.Get("Status_Queued"))
                    {
                        pkgStatusMsg = pkg.StatusMessage;
                    }
                    else
                    {
                        pkgStatusMsg = Loc.Get("Status_Completed");
                    }
                }
                else
                {
                    pkgStatusMsg = Loc.Get("Status_Paused");
                }

                var stepsArray = SafeSnapshotCollectionCore(pkg.NextTaskSteps);
                var stepDtos = stepsArray.Where(s => s != null).Select(s => new NextTaskStepDto
                {
                    Key = s.Key,
                    Name = s.Name,
                    State = s.State
                }).ToList();

                result.Add(new DownloadPackageDto
                {
                    Id = pkg.Id,
                    ParentPackageId = pkg.ParentPackageId,
                    Name = pkg.Name,
                    IsCustomName = pkg.IsCustomName,
                    SaveDirectory = pkg.SaveDirectory,
                    RequiresRecoveredPathConfirmation = pkg.RequiresRecoveredPathConfirmation,
                    IsEnabled = pkg.IsEnabled,
                    AutoExtractArchives = pkg.AutoExtractArchives,
                    LowResourceExtraction = pkg.LowResourceExtraction,
                    DeleteArchiveAfterExtraction = pkg.DeleteArchiveAfterExtraction,
                    MoveArchiveToRecycleBin = pkg.MoveArchiveToRecycleBin,
                    ExtractionDirectory = pkg.ExtractionDirectory,
                    AutoResolveHostLinks = pkg.AutoResolveHostLinks,
                    AutoPar2Repair = pkg.AutoPar2Repair,
                    IsExpanded = pkg.IsExpanded,
                    PackageIconKey = pkg.PackageIconKey,
                    MarkerColor = pkg.MarkerColor == PackageColor.None ? null : pkg.MarkerColor.ToString(),
                    TotalBytes = pkg.TotalBytes > 0 ? pkg.TotalBytes : (pkgTotal > 0 ? pkgTotal : 0),
                    DownloadedBytes = pkgDownloaded,
                    ProgressPercentage = pkgProgress,
                    Status = pkgStatus,
                    StatusMessage = pkgStatusMsg,
                    IsExtracted = pkg.IsExtracted,
                    PreviousExtractionItems = pkg.PreviousExtractionItems?.ToArray(),
                    PendingArchiveCleanup = pkg.PendingArchiveCleanup,
                    ExtractedFiles = pkg.ExtractedFiles.Length == 0 ? null : pkg.ExtractedFiles,
                    CreatedAt = pkg.CreatedAt,
                    StartedAt = pkg.StartedAt,
                    CompletedAt = pkg.CompletedAt,
                    ElapsedDurationMs = pkg.ElapsedDurationMs > 0 ? pkg.ElapsedDurationMs : (long)pkg.Duration.TotalMilliseconds,
                    NextTaskSteps = stepDtos,
                    Items = itemDtos
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[DownloadPersistenceService] Could not serialize a package", ex);
            }
        }

        return result;
    }

    internal static T[] SafeSnapshotCollection<T>(IEnumerable<T>? source, int maxRetries = 3)
    {
        if (source == null) return Array.Empty<T>();

        if (!IsTestEnvironment)
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher != null && app.Dispatcher.Thread?.IsAlive == true && !app.Dispatcher.HasShutdownStarted && !app.Dispatcher.CheckAccess())
            {
                try
                {
                    var op = app.Dispatcher.InvokeAsync(() => SafeSnapshotCollectionCore(source, maxRetries));
                    if (op.Task.Wait(TimeSpan.FromMilliseconds(500)))
                    {
                        return op.Result;
                    }
                }
                catch
                {
                    // Fall back to direct snapshot with retries
                }
            }
        }

        return SafeSnapshotCollectionCore(source, maxRetries);
    }

    internal static T[] SafeSnapshotCollectionCore<T>(IEnumerable<T>? source, int maxRetries = 3)
    {
        if (source == null) return Array.Empty<T>();

        List<T>? lastCaptured = null;

        for (int attempt = 0; attempt < maxRetries; attempt++)
        {
            bool lockTaken = false;
            object? syncRoot = (source is System.Collections.ICollection col) ? col.SyncRoot : null;

            try
            {
                if (syncRoot != null)
                {
                    Monitor.TryEnter(syncRoot, 50, ref lockTaken);
                }

                return source.ToArray();
            }
            catch (InvalidOperationException)
            {
                // Attempt to capture as many items as possible up to the point of modification
                try
                {
                    var partial = new List<T>();
                    using var enumerator = source.GetEnumerator();
                    while (true)
                    {
                        try
                        {
                            if (!enumerator.MoveNext())
                                break;
                        }
                        catch (InvalidOperationException)
                        {
                            break;
                        }
                        partial.Add(enumerator.Current);
                    }
                    if (partial.Count > 0)
                    {
                        lastCaptured = partial;
                    }
                }
                catch
                {
                    // Ignore partial enumeration errors
                }

                if (attempt < maxRetries - 1)
                {
                    Thread.Sleep(5);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("[DownloadPersistenceService] Could not snapshot the collection", ex);
                break;
            }
            finally
            {
                if (lockTaken && syncRoot != null)
                {
                    Monitor.Exit(syncRoot);
                }
            }
        }

        // Fallback: If source implements IList<T> (e.g. ObservableCollection<T>),
        // indexed access avoids enumerator version checking and can safely snapshot the list.
        if (source is IList<T> list)
        {
            try
            {
                var fallback = new List<T>();
                int count = list.Count;
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        if (i < list.Count)
                        {
                            fallback.Add(list[i]);
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
                if (fallback.Count > 0)
                {
                    return fallback.ToArray();
                }
            }
            catch
            {
                // Fall through to lastCaptured
            }
        }

        // If indexed access wasn't applicable or empty, safely use the items captured up to that point
        if (lastCaptured != null && lastCaptured.Count > 0)
        {
            return lastCaptured.ToArray();
        }

        return Array.Empty<T>();
    }

    public static List<DownloadPackageDto> SnapshotDtos(IEnumerable<DownloadPackage> packages) =>
        CaptureOnDispatcher(() => CreateDtos(packages), useDispatcher: !IsTestEnvironment);

    private static T CaptureOnDispatcher<T>(Func<T> capture, bool useDispatcher)
    {
        if (useDispatcher)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher?.Thread.IsAlive == true && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
            {
                try
                {
                    return dispatcher.Invoke(capture);
                }
                catch { }
            }
        }

        return capture();
    }

    private readonly record struct DownloadSnapshot(List<DownloadPackageDto> Dtos, long Sequence, ProtectedStorageLoad? Load);

    private DownloadSnapshot CaptureDownloads(IEnumerable<DownloadPackage> packages)
    {
        // Sequence the snapshot on the capture thread before it can be delayed by a background write.
        long sequence = Interlocked.Increment(ref _downloadSnapshotSequence);
        // A later read does not replace the collection still tracked by the debounce timer.
        var load = ReferenceEquals(packages, _trackedPackages) && _trackedLoad?.ConflictPath != null
            ? _trackedLoad : _downloadsLoad;
        return new(CreateDtosInternal(packages), sequence, load);
    }

    public void SaveDownloads(IEnumerable<DownloadPackage> packages, bool sync = false)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        try
        {
            var snapshot = CaptureOnDispatcher(() => CaptureDownloads(packages), useDispatcher: !IsTestEnvironment);
            SaveDownloadSnapshot(snapshot, sync);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[DownloadPersistenceService] Could not save downloads", ex);
        }
    }

    public void SaveDownloadsFromDtos(List<DownloadPackageDto> dtos, bool sync = false)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        SaveDownloadSnapshot(new(dtos, Interlocked.Increment(ref _downloadSnapshotSequence), _downloadsLoad), sync);
    }

    private void SaveDownloadSnapshot(DownloadSnapshot snapshot, bool sync)
    {
        if (sync) SaveDownloadsInternal(snapshot);
        else _scheduleDownloadsWrite(() => SaveDownloadsInternal(snapshot));
    }

    private bool SaveDownloadsInternal(DownloadSnapshot snapshot)
    {
        var (dtos, sequence, load) = snapshot;
        if (_hasDownloadsLoadFailed && dtos.Count == 0 && load?.ConflictPath == null)
        {
            if (!IsTestEnvironment)
            {
                AppLogger.Warn("[DownloadPersistenceService] Save aborted: Initial load failed, empty list will not overwrite existing data.");
            }
            return false;
        }

        try
        {
            var json = JsonSerializer.Serialize(dtos, _jsonOptions);

            lock (_fileLock)
            {
                // A background snapshot of the fallback must never target a reloaded primary.
                var conflict = load?.ConflictPath != null ? load : _downloadsLoad;
                string? conflictPath = conflict?.ConflictPath;
                if (sequence <= (conflictPath == null ? _lastSavedDownloadsSequence : conflict!.LastSavedSequence))
                    return true;

                var dir = Path.GetDirectoryName(_downloadsFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // If loading had previously failed but user now has items, create an emergency backup of the existing file before overwriting
                if (conflictPath == null && _hasDownloadsLoadFailed && File.Exists(_downloadsFilePath))
                {
                    try
                    {
                        var emergencyBak = _downloadsFilePath + $".emergency_{DateTime.Now:yyyyMMdd_HHmmss}.bak";
                        File.Copy(_downloadsFilePath, emergencyBak, overwrite: true);
                        _hasDownloadsLoadFailed = false;
                    }
                    catch { }
                }

                if (conflictPath == null) ProtectedStorageBackup.Update<List<DownloadPackageDto>>(_downloadsFilePath, _jsonOptions);

                var encryptedData = SecureAppDataStorage.EncryptString(json);
                string target = conflictPath ?? _downloadsFilePath;
                string tempFile = target + ".tmp";
                try
                {
                    File.WriteAllText(tempFile, encryptedData);
                    for (int i = 0; i < 3; i++)
                    {
                        try
                        {
                            File.Move(tempFile, target, overwrite: true);
                            if (conflictPath == null) _lastSavedDownloadsSequence = sequence;
                            else conflict!.LastSavedSequence = sequence;
                            return true;
                        }
                        catch (IOException) when (i < 2)
                        {
                            Thread.Sleep(25 * (i + 1));
                        }
                    }
                }
                finally
                {
                    try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[DownloadPersistenceService] Could not write downloads", ex);
            return false;
        }
    }

    public void SaveHistory(IEnumerable<DownloadPackage> historyPackages, bool sync = false)
    {
        if (!_isCustomPath && IsTestEnvironment) return;

        try
        {
            var dtos = SnapshotDtos(historyPackages);
            if (sync || _isCustomPath || IsTestEnvironment)
            {
                SaveHistoryInternal(dtos);
            }
            else
            {
                long seq = Interlocked.Increment(ref _latestHistorySaveSequence);
                Task.Run(() => SaveHistoryInternal(dtos, seq));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("[DownloadPersistenceService] Could not save history", ex);
        }
    }

    private bool SaveHistoryInternal(List<DownloadPackageDto> dtos, long sequence = 0)
    {
        if (_hasHistoryLoadFailed && dtos.Count == 0)
        {
            if (!IsTestEnvironment)
            {
                AppLogger.Warn("[DownloadPersistenceService] Save history aborted: Initial load failed, empty list will not overwrite existing data.");
            }
            return false;
        }

        string? tempFile = null;
        try
        {
            var json = JsonSerializer.Serialize(dtos, _jsonOptions);

            lock (_fileLock)
            {
                if (sequence > 0 && sequence < Volatile.Read(ref _latestHistorySaveSequence))
                {
                    return true;
                }

                var dir = Path.GetDirectoryName(_historyFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // If loading had previously failed but user now has history items, create an emergency backup before overwriting
                if (_hasHistoryLoadFailed && File.Exists(_historyFilePath))
                {
                    try
                    {
                        var emergencyBak = _historyFilePath + $".emergency_{DateTime.Now:yyyyMMdd_HHmmss}.bak";
                        File.Copy(_historyFilePath, emergencyBak, overwrite: true);
                        _hasHistoryLoadFailed = false;
                    }
                    catch { }
                }

                ProtectedStorageBackup.Update<List<DownloadPackageDto>>(_historyFilePath, _jsonOptions);

                var encryptedData = SecureAppDataStorage.EncryptString(json);
                tempFile = _historyFilePath + ".tmp";
                File.WriteAllText(tempFile, encryptedData);

                for (int i = 0; i < 3; i++)
                {
                    try
                    {
                        File.Move(tempFile, _historyFilePath, overwrite: true);
                        return true;
                    }
                    catch (IOException) when (i < 2)
                    {
                        Thread.Sleep(25 * (i + 1));
                    }
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("[DownloadPersistenceService] Could not write history", ex);
            return false;
        }
        finally
        {
            if (tempFile != null)
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }
    }

    public List<DownloadPackage> LoadHistory()
    {
        var result = new List<DownloadPackage>();
        if (!_isCustomPath && IsTestEnvironment) return result;

        try
        {
            string? raw = null;
            bool loadedFromBak = false;
            var bakFile = _historyFilePath + ".bak";

            lock (_fileLock)
            {
                bool primaryExists = File.Exists(_historyFilePath);
                bool bakExists = File.Exists(bakFile);

                if (primaryExists)
                {
                    raw = ReadFileWithRetry(_historyFilePath);
                    if (string.IsNullOrWhiteSpace(raw) && !IsTestEnvironment)
                    {
                        AppLogger.Warn("[DownloadPersistenceService] history.json exists but could not be read (possibly locked). Trying backup...");
                    }
                }

                if (string.IsNullOrWhiteSpace(raw) && bakExists)
                {
                    raw = ReadFileWithRetry(bakFile);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        loadedFromBak = true;
                        if (!IsTestEnvironment)
                        {
                            AppLogger.Warn("[DownloadPersistenceService] history.json was missing or unreadable, successfully loaded from history.json.bak.");
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(raw) && (primaryExists || bakExists))
                {
                    _hasHistoryLoadFailed = true;
                    if (!IsTestEnvironment)
                    {
                        AppLogger.Error("[DownloadPersistenceService] history.json and backup exist but could not be read.");
                    }
                    return result;
                }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    _hasHistoryLoadFailed = false;
                    return result;
                }
            }

            List<DownloadPackageDto>? dtos = null;
            try
            {
                var json = SecureAppDataStorage.DecryptString(raw);
                dtos = JsonSerializer.Deserialize<List<DownloadPackageDto>>(json, _jsonOptions);
            }
            catch (Exception dex)
            {
                if (!IsTestEnvironment)
                {
                    AppLogger.Error("[DownloadPersistenceService] Error deserializing history", dex);
                }

                if (!loadedFromBak)
                {
                    try
                    {
                        var corruptBackup = _historyFilePath + $".corrupt_{DateTime.Now:yyyyMMdd_HHmmss}.bak";
                        if (File.Exists(_historyFilePath))
                        {
                            File.Copy(_historyFilePath, corruptBackup, overwrite: true);
                        }

                        if (File.Exists(bakFile))
                        {
                            var bakRaw = ReadFileWithRetry(bakFile);
                            if (!string.IsNullOrWhiteSpace(bakRaw))
                            {
                                var bakJson = SecureAppDataStorage.DecryptString(bakRaw);
                                dtos = JsonSerializer.Deserialize<List<DownloadPackageDto>>(bakJson, _jsonOptions);
                                if (dtos != null && !IsTestEnvironment)
                                {
                                    AppLogger.Warn("[DownloadPersistenceService] History successfully restored from backup.");
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (dtos == null)
                {
                    _hasHistoryLoadFailed = true;
                    return result;
                }
            }

            if (dtos == null)
                return result;

            _hasHistoryLoadFailed = false;

            foreach (var pkgDto in dtos)
            {
                var cleanSaveDir = SanitizeSavedPackageDirectory(pkgDto.SaveDirectory, pkgDto.Name, pkgDto.IsCustomName);
                var package = new DownloadPackage
                {
                    Id = pkgDto.Id,
                    ParentPackageId = pkgDto.ParentPackageId,
                    Name = pkgDto.Name,
                    IsCustomName = pkgDto.IsCustomName,
                    SaveDirectory = cleanSaveDir,
                    RequiresRecoveredPathConfirmation = pkgDto.RequiresRecoveredPathConfirmation,
                    IsEnabled = pkgDto.IsEnabled,
                    AutoExtractArchives = pkgDto.AutoExtractArchives,
                    PendingArchiveCleanup = pkgDto.PendingArchiveCleanup,
                    LowResourceExtraction = pkgDto.LowResourceExtraction,
                    DeleteArchiveAfterExtraction = pkgDto.DeleteArchiveAfterExtraction,
                    MoveArchiveToRecycleBin = pkgDto.MoveArchiveToRecycleBin,
                    ExtractionDirectory = pkgDto.ExtractionDirectory,
                    AutoResolveHostLinks = ResolveHostLinksOption(pkgDto),
                    AutoPar2Repair = pkgDto.AutoPar2Repair,
                    IsExpanded = pkgDto.IsExpanded,
                    PackageIconKey = pkgDto.PackageIconKey,
                    MarkerColor = ReadMarkerColor(pkgDto.MarkerColor),
                    CreatedAt = pkgDto.CreatedAt,
                    StartedAt = pkgDto.StartedAt,
                    CompletedAt = pkgDto.CompletedAt,
                    ElapsedDurationMs = pkgDto.ElapsedDurationMs
                };

                var items = new List<DownloadItem>(pkgDto.Items?.Count ?? 0);
                if (pkgDto.Items != null)
                {
                    foreach (var itemDto in pkgDto.Items)
                    {
                        var itemSavePath = itemDto.SaveFilePath;
                        if (!string.IsNullOrWhiteSpace(cleanSaveDir))
                        {
                            bool directoryMismatch = true;
                            try
                            {
                                directoryMismatch = string.IsNullOrWhiteSpace(itemSavePath) ||
                                                    !string.Equals(Path.GetDirectoryName(itemSavePath), cleanSaveDir, StringComparison.OrdinalIgnoreCase);
                            }
                            catch { }

                            if (!string.IsNullOrWhiteSpace(itemDto.FileName) && directoryMismatch)
                            {
                                try
                                {
                                    itemSavePath = Path.Combine(cleanSaveDir, itemDto.FileName);
                                }
                                catch { }
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(itemSavePath))
                        {
                            try
                            {
                                if (Path.IsPathRooted(itemSavePath))
                                {
                                    var recoveredDir = Path.GetDirectoryName(itemSavePath);
                                    if (!string.IsNullOrWhiteSpace(recoveredDir))
                                    {
                                        cleanSaveDir = recoveredDir;
                                        package.SaveDirectory = recoveredDir;
                                    }
                                }
                            }
                            catch { }
                        }

                        var item = new DownloadItem
                        {
                            Id = itemDto.Id,
                            PackageId = package.Id,
                            OriginalUrl = itemDto.OriginalUrl,
                            DirectDownloadUrl = itemDto.DirectDownloadUrl,
                            FileName = itemDto.FileName,
                            IsCustomName = itemDto.IsCustomName,
                            HosterName = itemDto.HosterName,
                            HosterIconKey = itemDto.HosterIconKey,
                            TotalBytes = itemDto.TotalBytes,
                            DownloadedBytes = itemDto.DownloadedBytes,
                            ErrorMessage = itemDto.ErrorMessage,
                            SaveFilePath = itemSavePath,
                            Cookies = itemDto.Cookies,
                            CookieContext = itemDto.CookieContext ?? DownloadCookieContext.FromHeader(
                                string.IsNullOrWhiteSpace(itemDto.DirectDownloadUrl) ? itemDto.OriginalUrl : itemDto.DirectDownloadUrl,
                                itemDto.Cookies),
                            UserAgent = itemDto.UserAgent,
                            Referer = itemDto.Referer,
                            IsEnabled = itemDto.IsEnabled,
                            CreatedAt = itemDto.CreatedAt,
                            AddedOrderIndex = itemDto.AddedOrderIndex,
                            StartedAt = itemDto.StartedAt,
                            CompletedAt = itemDto.CompletedAt,
                            ElapsedDurationMs = itemDto.ElapsedDurationMs,
                            Status = itemDto.Status,
                            StatusMessage = itemDto.StatusMessage,
                            ProgressPercentage = itemDto.ProgressPercentage,
                            ExpectedChecksum = itemDto.ExpectedChecksum,
                            ExpectedChecksumHasKnownSource = itemDto.ExpectedChecksumHasKnownSource,
                            CalculatedChecksum = itemDto.CalculatedChecksum,
                            RejectedFiles = itemDto.RejectedFiles,
                            PendingVerification = itemDto.PendingVerification,
                            RetryCount = itemDto.PendingVerification?.RetryCount ?? 0,
                            IsMetadataResolved = itemDto.IsMetadataResolved || itemDto.TotalBytes > 0 || itemDto.DownloadedBytes > 0 || itemDto.Status == DownloadStatus.Completed
                        };

                        item.RestoreDownloadFailure(itemDto.FailureDetails);
                        items.Add(item);
                    }
                }

                // Historical packages are already completed; prevent re-triggering completion notification
                package.HasCompletedNotified = true;

                RestorePackageItemsAndSteps(package, pkgDto, items);

                bool isAllDone = (package.NextTaskSteps.Count > 0 && package.NextTaskSteps.All(s => s.State == NextTaskStepState.Done)) ||
                                 pkgDto.StatusMessage == Loc.Get("Status_CompletedAndExtracted") ||
                                 pkgDto.StatusMessage == "Fertig & Entpackt" ||
                                 pkgDto.StatusMessage == "Completed & Extracted";

                if (isAllDone && package.AutoExtractArchives)
                {
                    RestoreCompletedExtractionSteps(package, pkgDto);
                }
                else if (!string.IsNullOrWhiteSpace(pkgDto.StatusMessage) &&
                         Extractor.ExtractionErrorClassifier.IsExtractionErrorStatus(pkgDto.StatusMessage))
                {
                    package.StatusMessage = pkgDto.StatusMessage;
                }
                else if (LocalizationService.Instance.IsKnownText(pkgDto.StatusMessage, "Status_CompletedExtractionError") ||
                         pkgDto.StatusMessage is "Entpackfehler" or "Extraction error")
                {
                    package.StatusMessage = Loc.Get("Status_CompletedExtractionError");
                }

                if (package.HasPendingArchiveCleanup)
                {
                    package.SetNextTaskFailed("Cleanup");
                    package.StatusMessage = package.PendingArchiveCleanup!.RecycleArchives ? Loc.Get("Status_ArchiveRecycleFailed")
                        : Loc.Format("Status_ArchiveCleanupFailed", package.PendingArchiveCleanup.Files.Length);
                }

                package.IsExtracted = pkgDto.IsExtracted ||
                                      (package.NextTaskSteps.Count > 0 && package.NextTaskSteps.Any(s => s.Key == "Extract" && s.State == NextTaskStepState.Done)) ||
                                      isAllDone;

                if (package.CheckIsFullyCompleted())
                {
                    package.HasCompletedNotified = true;
                }

                result.Add(package);
            }

            RelinkPackageHierarchy(result);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[DownloadPersistenceService] Error loading history", ex);
            _hasHistoryLoadFailed = true;
        }

        return result;
    }

    private static void RestoreCompletedExtractionSteps(DownloadPackage package, DownloadPackageDto savedPackage)
    {
        // An extraction result does not override an explicitly unfinished PAR2 step.
        bool par2Incomplete = savedPackage.NextTaskSteps?.Any(step => step.Key == "Par2" && step.State != NextTaskStepState.Done) == true;
        package.StatusMessage = Loc.Get("Status_CompletedAndExtracted");
        foreach (var step in package.NextTaskSteps)
        {
            if (step.Key != "Par2" || !par2Incomplete)
                step.State = NextTaskStepState.Done;
        }
    }

    private static void RestorePackageItemsAndSteps(DownloadPackage package, DownloadPackageDto savedPackage, List<DownloadItem> items)
    {
        // Keep prior extraction results even if the archive no longer exists.
        package.ExtractedFiles = savedPackage.ExtractedFiles ?? [];
        package.PreviousExtractionItems = savedPackage.PreviousExtractionItems?.ToHashSet();
        var extract = savedPackage.NextTaskSteps?.FirstOrDefault(step => step.Key == "Extract");
        package.IsExtracted = savedPackage.IsExtracted ||
            savedPackage.StatusMessage is "Fertig & Entpackt" or "Completed & Extracted" ||
            savedPackage.StatusMessage == Loc.Get("Status_CompletedAndExtracted");
        if (extract?.State is NextTaskStepState.Done or NextTaskStepState.Failed)
            package.NextTaskSteps.Add(new NextTaskStep { Key = "Extract", State = extract.State });
        package.AddItems(items);

        if (savedPackage.NextTaskSteps == null) return;
        if (savedPackage.NextTaskSteps.Any(step => step.Key == "Par2"))
            package.RestorePar2StepAvailability();
        foreach (var savedStep in savedPackage.NextTaskSteps)
        {
            var step = package.NextTaskSteps.FirstOrDefault(step => step.Key == savedStep.Key);
            if (step != null)
                step.State = savedStep.State == NextTaskStepState.Running ? NextTaskStepState.Pending : savedStep.State;
        }
    }

    public List<DownloadPackage> LoadDownloads()
    {
        var result = new List<DownloadPackage>();
        if (!_isCustomPath && IsTestEnvironment) return result;

        try
        {
            string? raw = null;
            bool loadedFromBak = false;
            var bakFile = _downloadsFilePath + ".bak";

            lock (_fileLock)
            {
                _downloadsLoad = new ProtectedStorageLoad(_downloadsFilePath, _isCustomPath ? null : ProtectedStorageLoad.AskToRetry);
                raw = _downloadsLoad.Read(_downloadsFilePath, out bool primaryExists);
                bool bakExists = false;
                if (string.IsNullOrWhiteSpace(raw))
                {
                    raw = _downloadsLoad.Read(bakFile, out bakExists);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        loadedFromBak = true;
                        if (!IsTestEnvironment)
                        {
                            AppLogger.Warn("[DownloadPersistenceService] downloads.json was missing or unreadable, successfully loaded from downloads.json.bak.");
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(raw) && (primaryExists || bakExists))
                {
                    _hasDownloadsLoadFailed = true;
                    if (!IsTestEnvironment)
                    {
                        AppLogger.Error("[DownloadPersistenceService] downloads.json and backup exist but could not be read.");
                    }
                    if (_downloadsLoad.ConflictPath == null) NotifyUserLoadFailure();
                    return result;
                }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    _hasDownloadsLoadFailed = false;
                    return result;
                }
            }

            List<DownloadPackageDto>? dtos = null;
            try
            {
                var json = SecureAppDataStorage.DecryptString(raw);
                dtos = JsonSerializer.Deserialize<List<DownloadPackageDto>>(json, _jsonOptions);
            }
            catch (Exception dex)
            {
                if (!IsTestEnvironment)
                {
                    AppLogger.Error("[DownloadPersistenceService] Error deserializing downloads", dex);
                }

                if (!loadedFromBak)
                {
                    try
                    {
                        var corruptBackup = _downloadsFilePath + $".corrupt_{DateTime.Now:yyyyMMdd_HHmmss}.bak";
                        if (File.Exists(_downloadsFilePath))
                        {
                            File.Copy(_downloadsFilePath, corruptBackup, overwrite: true);
                        }

                        var bakRaw = _downloadsLoad.Read(bakFile, out _);
                        if (!string.IsNullOrWhiteSpace(bakRaw))
                        {
                            var bakJson = SecureAppDataStorage.DecryptString(bakRaw);
                            dtos = JsonSerializer.Deserialize<List<DownloadPackageDto>>(bakJson, _jsonOptions);
                            if (dtos != null && !IsTestEnvironment)
                            {
                                AppLogger.Warn("[DownloadPersistenceService] Downloads successfully restored from backup.");
                            }
                        }
                    }
                    catch { }
                }

                if (dtos == null)
                {
                    _hasDownloadsLoadFailed = true;
                    NotifyUserLoadFailure();
                    return result;
                }
            }

            if (dtos == null)
            {
                _hasDownloadsLoadFailed = true;
                NotifyUserLoadFailure();
                return result;
            }

            _hasDownloadsLoadFailed = false;

            foreach (var pkgDto in dtos)
            {
                var cleanSaveDir = SanitizeSavedPackageDirectory(pkgDto.SaveDirectory, pkgDto.Name, pkgDto.IsCustomName);
                var package = new DownloadPackage
                {
                    Id = pkgDto.Id,
                    ParentPackageId = pkgDto.ParentPackageId,
                    Name = pkgDto.Name,
                    IsCustomName = pkgDto.IsCustomName,
                    SaveDirectory = cleanSaveDir,
                    RequiresRecoveredPathConfirmation = pkgDto.RequiresRecoveredPathConfirmation,
                    IsEnabled = pkgDto.IsEnabled,
                    AutoExtractArchives = pkgDto.AutoExtractArchives,
                    PendingArchiveCleanup = pkgDto.PendingArchiveCleanup,
                    LowResourceExtraction = pkgDto.LowResourceExtraction,
                    DeleteArchiveAfterExtraction = pkgDto.DeleteArchiveAfterExtraction,
                    MoveArchiveToRecycleBin = pkgDto.MoveArchiveToRecycleBin,
                    ExtractionDirectory = pkgDto.ExtractionDirectory,
                    AutoResolveHostLinks = ResolveHostLinksOption(pkgDto),
                    AutoPar2Repair = pkgDto.AutoPar2Repair,
                    IsExpanded = pkgDto.IsExpanded,
                    PackageIconKey = pkgDto.PackageIconKey,
                    MarkerColor = ReadMarkerColor(pkgDto.MarkerColor),
                    CreatedAt = pkgDto.CreatedAt,
                    StartedAt = pkgDto.StartedAt,
                    CompletedAt = pkgDto.CompletedAt,
                    ElapsedDurationMs = pkgDto.ElapsedDurationMs
                };

                var items = new List<DownloadItem>(pkgDto.Items?.Count ?? 0);
                if (pkgDto.Items != null)
                {
                    foreach (var itemDto in pkgDto.Items)
                    {
                        var itemSavePath = itemDto.SaveFilePath;
                        if (!string.IsNullOrWhiteSpace(cleanSaveDir))
                        {
                            bool directoryMismatch = true;
                            try
                            {
                                directoryMismatch = string.IsNullOrWhiteSpace(itemSavePath) ||
                                                    !string.Equals(Path.GetDirectoryName(itemSavePath), cleanSaveDir, StringComparison.OrdinalIgnoreCase);
                            }
                            catch { }

                            if (!string.IsNullOrWhiteSpace(itemDto.FileName) && directoryMismatch)
                            {
                                try
                                {
                                    itemSavePath = Path.Combine(cleanSaveDir, itemDto.FileName);
                                }
                                catch { }
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(itemSavePath))
                        {
                            try
                            {
                                if (Path.IsPathRooted(itemSavePath))
                                {
                                    var recoveredDir = Path.GetDirectoryName(itemSavePath);
                                    if (!string.IsNullOrWhiteSpace(recoveredDir))
                                    {
                                        cleanSaveDir = recoveredDir;
                                        package.SaveDirectory = recoveredDir;
                                    }
                                }
                            }
                            catch { }
                        }

                        var item = new DownloadItem
                        {
                            Id = itemDto.Id,
                            PackageId = package.Id,
                            OriginalUrl = itemDto.OriginalUrl,
                            DirectDownloadUrl = itemDto.DirectDownloadUrl,
                            FileName = itemDto.FileName,
                            IsCustomName = itemDto.IsCustomName,
                            HosterName = itemDto.HosterName,
                            HosterIconKey = itemDto.HosterIconKey,
                            TotalBytes = itemDto.TotalBytes,
                            DownloadedBytes = itemDto.DownloadedBytes,
                            ErrorMessage = itemDto.ErrorMessage,
                            SaveFilePath = itemSavePath,
                            Cookies = itemDto.Cookies,
                            CookieContext = itemDto.CookieContext ?? DownloadCookieContext.FromHeader(
                                string.IsNullOrWhiteSpace(itemDto.DirectDownloadUrl) ? itemDto.OriginalUrl : itemDto.DirectDownloadUrl,
                                itemDto.Cookies),
                            UserAgent = itemDto.UserAgent,
                            Referer = itemDto.Referer,
                            IsEnabled = itemDto.IsEnabled,
                            CreatedAt = itemDto.CreatedAt,
                            AddedOrderIndex = itemDto.AddedOrderIndex,
                            StartedAt = itemDto.StartedAt,
                            CompletedAt = itemDto.CompletedAt,
                            ElapsedDurationMs = itemDto.ElapsedDurationMs,
                            ExpectedChecksum = itemDto.ExpectedChecksum,
                            ExpectedChecksumHasKnownSource = itemDto.ExpectedChecksumHasKnownSource,
                            CalculatedChecksum = itemDto.CalculatedChecksum,
                            RejectedFiles = itemDto.RejectedFiles,
                            IsMetadataResolved = itemDto.IsMetadataResolved || itemDto.TotalBytes > 0 || itemDto.DownloadedBytes > 0 || itemDto.Status == DownloadStatus.Completed
                        };

                        if (itemDto.Status != DownloadStatus.Completed && item.RejectedFiles == null)
                        {
                            item.PendingVerification = itemDto.PendingVerification;
                            // Older snapshots only recorded the publication time. It cannot prove ownership.
                            if (item.PendingVerification == null && item.CompletedAt.HasValue && Path.Exists(item.SaveFilePath))
                                item.PendingVerification = new(null, 0);
                            item.RetryCount = item.PendingVerification?.RetryCount ?? 0;
                        }

                        // Published files never resume from orphaned sidecars.
                        if (itemDto.Status != DownloadStatus.Completed && item.PendingVerification == null)
                            RestorePartialFileProgress(item);

                        if (itemDto.Status == DownloadStatus.Completed)
                        {
                            item.Status = DownloadStatus.Completed;
                            item.StatusMessage = item.GetCompletedStatusMessage();
                            item.ProgressPercentage = 100.0;
                            if (item.TotalBytes > 0 && item.DownloadedBytes < item.TotalBytes)
                            {
                                item.DownloadedBytes = item.TotalBytes;
                            }
                        }
                        else
                        {
                            item.Status = DownloadStatus.Paused;
                            if (!item.IsEnabled)
                            {
                                item.StatusMessage = Loc.Get("Status_Skipped");
                            }
                            else
                            {
                                item.StatusMessage = Loc.Get("Status_Paused");
                            }

                            if (item.TotalBytes > 0)
                            {
                                item.ProgressPercentage = Math.Clamp((double)item.DownloadedBytes / item.TotalBytes * 100.0, 0, 100);
                            }
                        }

                        item.SpeedBytesPerSecond = 0;
                        item.RemainingSeconds = 0;

                        item.RestoreDownloadFailure(itemDto.FailureDetails);
                        items.Add(item);
                    }
                }

                bool wasNotified = !package.HasPendingArchiveCleanup && pkgDto.Items?.Any(item => item.IsEnabled) == true &&
                    pkgDto.Items.Where(item => item.IsEnabled).All(item => item.Status == DownloadStatus.Completed) &&
                    (!package.AutoExtractArchives || pkgDto.IsExtracted ||
                     pkgDto.NextTaskSteps?.All(step => step.State == NextTaskStepState.Done) == true ||
                     pkgDto.StatusMessage is "Fertig & Entpackt" or "Completed & Extracted" ||
                     pkgDto.StatusMessage == Loc.Get("Status_CompletedAndExtracted"));
                // Suppress notifications while the items and their saved extraction states are restored.
                package.HasCompletedNotified = true;
                RestorePackageItemsAndSteps(package, pkgDto, items);

                bool isAllDone = (package.NextTaskSteps.Count > 0 && package.NextTaskSteps.All(s => s.State == NextTaskStepState.Done)) ||
                                 pkgDto.StatusMessage == Loc.Get("Status_CompletedAndExtracted") ||
                                 pkgDto.StatusMessage == "Fertig & Entpackt" ||
                                 pkgDto.StatusMessage == "Completed & Extracted";

                if (isAllDone && package.AutoExtractArchives)
                {
                    RestoreCompletedExtractionSteps(package, pkgDto);
                }
                else if (!string.IsNullOrWhiteSpace(pkgDto.StatusMessage) &&
                         Extractor.ExtractionErrorClassifier.IsExtractionErrorStatus(pkgDto.StatusMessage))
                {
                    package.StatusMessage = pkgDto.StatusMessage;
                }
                else if (LocalizationService.Instance.IsKnownText(pkgDto.StatusMessage, "Status_CompletedExtractionError") ||
                         pkgDto.StatusMessage is "Entpackfehler" or "Extraction error")
                {
                    package.StatusMessage = Loc.Get("Status_CompletedExtractionError");
                }

                if (package.HasPendingArchiveCleanup)
                {
                    package.SetNextTaskFailed("Cleanup");
                    package.StatusMessage = package.PendingArchiveCleanup!.RecycleArchives ? Loc.Get("Status_ArchiveRecycleFailed")
                        : Loc.Format("Status_ArchiveCleanupFailed", package.PendingArchiveCleanup.Files.Length);
                }

                package.IsExtracted = pkgDto.IsExtracted ||
                                      (package.NextTaskSteps.Count > 0 && package.NextTaskSteps.Any(s => s.Key == "Extract" && s.State == NextTaskStepState.Done)) ||
                                      isAllDone;

                package.HasCompletedNotified = wasNotified || package.CheckIsFullyCompleted();

                result.Add(package);
            }

            RelinkPackageHierarchy(result);
        }
        catch (Exception ex)
        {
            AppLogger.Error("[DownloadPersistenceService] Error loading downloads", ex);
            _hasDownloadsLoadFailed = true;
            NotifyUserLoadFailure();
        }

        return result;
    }

    /// <summary>
    /// Rebuilds the single-level package hierarchy from saved parent IDs.
    /// </summary>
    public static void RelinkPackageHierarchy(IEnumerable<DownloadPackage> packages)
    {
        if (packages == null) return;
        var list = packages.Distinct().ToArray();
        var byId = list.ToLookup(package => package.Id);
        // Freeze the saved roots so repairing one link cannot change the outcome of another.
        var roots = list.Where(package => FindParent(package) == null).ToHashSet();

        foreach (var package in list)
            package.ClippedPackages.Clear();

        foreach (var package in list)
        {
            var parent = FindParent(package);
            if (parent != null && roots.Contains(parent))
            {
                package.ParentPackageName = parent.Name;
                parent.ClippedPackages.Add(package);
            }
            else
            {
                package.ParentPackageId = null;
                package.ParentPackageName = null;
            }
        }

        DownloadPackage? FindParent(DownloadPackage package) =>
            package.ParentPackageId is { } id && id != package.Id ? byId[id].FirstOrDefault() : null;
    }

    public static string SanitizeSavedPackageDirectory(string? savedDir, string? packageName, bool isCustomName = false)
    {
        // An existing directory remains authoritative even when only the package label changed.
        if (isCustomName || Directory.Exists(savedDir))
            return savedDir ?? string.Empty;

        if (string.IsNullOrWhiteSpace(savedDir))
            return string.Empty;

        var dirName = Path.GetFileName(savedDir.TrimEnd('\\', '/'));
        if (!string.IsNullOrWhiteSpace(dirName) &&
            (Extractor.PackageGrouper.IsGenericOrCrypticName(dirName) || Extractor.LinkExtractor.IsPureNumericOrHash(dirName)) &&
            !string.IsNullOrWhiteSpace(packageName) &&
            !Extractor.PackageGrouper.IsGenericOrCrypticName(packageName))
        {
            var parentDir = Path.GetDirectoryName(savedDir.TrimEnd('\\', '/'));
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                return Path.Combine(parentDir, Extractor.PackageGrouper.MakeSafeDirectoryName(packageName));
            }
        }

        return savedDir;
    }

    private static PackageColor ReadMarkerColor(string? key) =>
        Enum.TryParse<PackageColor>(key, out var color) && Enum.IsDefined(color) && color.ToString() == key
            ? color : PackageColor.None;

    private static bool ResolveHostLinksOption(DownloadPackageDto pkgDto)
    {
        return pkgDto.AutoResolveHostLinks;
    }
}
